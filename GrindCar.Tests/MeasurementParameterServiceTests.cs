using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GrindCar.Definitions;
using GrindCar.Models.PointCloud;
using GrindCar.Models.Measurement;
using GrindCar.Models.Rail;
using GrindCar.Services;
using GrindCar.Services.Measurement;
using GrindCar.Services.Rail;
using GrindCar.Services.Rail.Core;
using Xunit;

namespace GrindCar.Tests;

public class MeasurementParameterServiceTests
{
    private sealed class ImmediateProgress<T> : IProgress<T>
    {
        private readonly Action<T> _report;
        public ImmediateProgress(Action<T> report) => _report = report;
        public void Report(T value) => _report(value);
    }

    [Fact]
    public async Task WriteGrindingTimesAsync_WithUnsupportedAngles_RejectsEntireBatchBeforeConnecting()
    {
        var plcClient = new FakePlcClient();
        var service = new MeasurementParameterService((ipAddress, port) => plcClient);
        var results = new[]
        {
            new MeasurementGrindingTimesResult(0, 0.1, 2),
            new MeasurementGrindingTimesResult(999, 0.1, 2),
            new MeasurementGrindingTimesResult(-999, 0.1, 2)
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.WriteGrindingTimesAsync("127.0.0.1", 502, results));

        Assert.Contains("999", error.Message);
        Assert.Contains("-999", error.Message);
        Assert.Contains("整批未写入", error.Message);
        Assert.False(plcClient.ConnectCalled);
        Assert.Empty(plcClient.WrittenInt32Values);
    }

    [Fact]
    public async Task WriteGrindingTimesAsync_UsesConfirmedGrindingTimes()
    {
        var plcClient = new FakePlcClient();
        var service = new MeasurementParameterService((ipAddress, port) => plcClient);
        var results = new[]
        {
            new MeasurementGrindingTimesResult(0, 0.01, 7)
        };

        await service.WriteGrindingTimesAsync("127.0.0.1", 502, results);

        ushort expectedAddress = MotorParameterDefinitions.MeasurementGrindingTimesAddresses[0];
        Assert.True(plcClient.ConnectCalled);
        Assert.True(plcClient.DisconnectCalled);
        Assert.Equal(7, plcClient.WrittenInt32Values[expectedAddress]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunMeasurementWorkflowAsync_CompleteGroup_SnapshotsExcludeTrailingHalfGroup(bool trailingHalfGroup)
    {
        var plcClient = new FakePlcClient(
            captureTriggerValues: trailingHalfGroup
                ? new[] { true, false, true, false, true } : new[] { true, false, true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("SN-LEFT", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("SN-RIGHT", PointCloudDeviceSide.Right)
        };
        var capturedSerialNumbers = new List<string>();
        bool measurementEnded = false;
        var stages = new List<MeasurementWorkflowStage>();
        var profiles = new List<MeasurementRepresentativeProfile>();
        var service = new MeasurementParameterService(
            (ipAddress, port) => plcClient,
            () => devices,
            () => new PointCloudCaptureSettings(1.0, 10),
            (device, settings, archiveContext) =>
            {
                capturedSerialNumbers.Add(device.SerialNumber);
                return new[] { new RailProfilePoint(capturedSerialNumbers.Count, 1.0) };
            },
            (angles, representativePoints) =>
                new GrindDepthCalculationResult(
                    angles.Select(angle => new GrindDepthResult(angle, 0.1)).ToArray(),
                    representativePoints));

        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync(
            "127.0.0.1",
            502,
            measurementEnded: () => measurementEnded = true,
            stageProgress: new ImmediateProgress<MeasurementWorkflowStage>(stages.Add),
            profileProgress: new ImmediateProgress<MeasurementRepresentativeProfile>(profiles.Add));

        Assert.Equal(MeasurementWorkflowStage.Positioning, stages.First());
        Assert.Equal(MeasurementWorkflowStage.Calculating, stages.Last());
        Assert.Contains(MeasurementWorkflowStage.Capturing, stages);
        Assert.Equal(2, stages.Count(stage => stage == MeasurementWorkflowStage.Calculating));
        Assert.DoesNotContain(MeasurementWorkflowStage.Writing, stages);
        Assert.True(measurementEnded);
        Assert.Equal(1, result.SampleCount);
        Assert.Single(profiles);
        Assert.Same(profiles[0], result.RepresentativeProfiles[0]);
        Assert.Single(result.RepresentativeProfiles);
        Assert.Equal(new[] { new RailProfilePoint(1, 1), new RailProfilePoint(2, 1) },
            result.RepresentativeProfiles[0].Points);
        Assert.Equal(trailingHalfGroup ? new[] { "SN-LEFT", "SN-RIGHT", "SN-LEFT" }
            : new[] { "SN-LEFT", "SN-RIGHT" }, capturedSerialNumbers);
        Assert.Equal(1, plcClient.CountWrites(MotorParameterDefinitions.MeasurementMotionStartAddress, true));
        Assert.Equal(trailingHalfGroup ? 3 : 2,
            plcClient.CountWrites(MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress, true));
        plcClient = new FakePlcClient(
            captureTriggerValues: new[] { true, false, true });
        var messages = new List<string>();
        MeasurementGrindingWorkflowResult completed = await service.RunMeasurementWorkflowAsync("127.0.0.1", 502,
            progress: new ImmediateProgress<string>(messages.Add),
            profileProgress: new ImmediateProgress<MeasurementRepresentativeProfile>(_ => throw new InvalidOperationException("绘图通知故障")));
        Assert.Equal(1, completed.SampleCount);
        Assert.Contains(messages, message => message.Contains("首页廓形通知失败"));
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_WaitsForEachM61AndResetBeforeFinishingOnM65()
    {
        var plc = new FakePlcClient(
            captureTriggerValues: new[] { true, false, true, false, true, false },
            profileEndValues: new[] { false, true, true, false, false, true, false })
        {
            StartupIdleReads = 1
        };
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("L", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("R", PointCloudDeviceSide.Right)
        };
        var captures = new List<(string SerialNumber, int AcknowledgedDevices)>();
        ushort completionAddress = MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress;
        var service = new MeasurementParameterService((_, _) => plc, () => devices,
            () => new PointCloudCaptureSettings(1, 10),
            (device, _, _) =>
            {
                captures.Add((device.SerialNumber, plc.CountWrites(completionAddress, true)));
                return new[] { new RailProfilePoint(1, 1) };
            },
            (angles, points) => new GrindDepthCalculationResult(
                angles.Select(angle => new GrindDepthResult(angle, 0.1)).ToArray(), points));

        int acknowledgedAtWorkflowEnd = -1;
        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync("127.0.0.1", 502,
            measurementEnded: () => acknowledgedAtWorkflowEnd = plc.CountWrites(completionAddress, true));

        Assert.Equal(new[] { ("L", 0), ("R", 1) }, captures);
        Assert.Equal(2, acknowledgedAtWorkflowEnd);
        Assert.Equal(1, result.SampleCount);
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_M60StaysTrue_OnlyCapturesOnce()
    {
        var plcClient = new FakePlcClient(
            captureTriggerValues: new[] { true, true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("SN-LEFT", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("SN-RIGHT", PointCloudDeviceSide.Right)
        };
        int captureCount = 0;
        var service = new MeasurementParameterService(
            (ipAddress, port) => plcClient,
            () => devices,
            () => new PointCloudCaptureSettings(1.0, 10),
            (device, settings, archiveContext) =>
            {
                captureCount++;
                return new[] { new RailProfilePoint(1.0, 1.0) };
            },
            (angles, representativePoints) =>
                new GrindDepthCalculationResult(
                    angles.Select(angle => new GrindDepthResult(angle, 0.1)).ToArray(),
                    representativePoints));

        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync("127.0.0.1", 502);
        Assert.Equal(0, result.SampleCount);
        Assert.Equal(1, result.SkippedSampleCount);
        Assert.Empty(result.Results);
        Assert.Equal(1, captureCount);
        Assert.Equal(1, plcClient.CountWrites(MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress, true));
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_M65StopsAfterOneDevice_ReportsIncompleteSample()
    {
        var plcClient = new FakePlcClient(
            captureTriggerValues: new[] { true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("SN-LEFT", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("SN-RIGHT", PointCloudDeviceSide.Right)
        };
        var service = new MeasurementParameterService(
            (ipAddress, port) => plcClient,
            () => devices,
            () => new PointCloudCaptureSettings(1.0, 10),
            (device, settings, archiveContext) => new[] { new RailProfilePoint(1.0, 1.0) },
            (angles, representativePoints) =>
                new GrindDepthCalculationResult(
                    angles.Select(angle => new GrindDepthResult(angle, 0.1)).ToArray(),
                    representativePoints));

        var messages = new List<string>();
        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync(
            "127.0.0.1", 502, new ImmediateProgress<string>(messages.Add));
        Assert.Equal(0, result.SampleCount);
        Assert.Equal(1, result.SkippedSampleCount);
        Assert.Empty(result.Results);
        Assert.Contains(messages, message => message.Contains("缺少另一侧测量数据"));
        Assert.Equal(1, plcClient.CountWrites(MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunMeasurementWorkflowAsync_FirstGroupInvalid_ContinuesWithNextGroup(bool postGrindingInspection)
    {
        var plc = new FakePlcClient(
            new[] { true, false, true, false, true, false, true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("L", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("R", PointCloudDeviceSide.Right)
        };
        var snapshots = new List<MeasurementRepresentativeProfile>();
        var messages = new List<string>();
        var service = new MeasurementParameterService((_, _) => plc, () => devices,
            () => new PointCloudCaptureSettings(1, 10),
            (device, _, archive) =>
            {
                if (archive!.SampleIndex == 1)
                {
                    if (device.Side == PointCloudDeviceSide.Right)
                        throw new RepresentativeProfileExtractionException("点云有效点不足。");

                    return new[] { new RailProfilePoint(3, 20) };
                }

                return new[] { new RailProfilePoint(0, 1), new RailProfilePoint(1, 1) };
            },
            (angles, points) => new GrindDepthCalculationResult(
                angles.Select(angle => new GrindDepthResult(angle, 0.1)).ToArray(), points));

        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync(
            "127.0.0.1", 502, new ImmediateProgress<string>(messages.Add),
            profileProgress: new ImmediateProgress<MeasurementRepresentativeProfile>(snapshots.Add),
            postGrindingInspection: postGrindingInspection);

        Assert.Equal(1, result.SampleCount);
        Assert.Equal(1, result.SkippedSampleCount);
        MeasurementRepresentativeProfile profile = Assert.Single(result.RepresentativeProfiles);
        Assert.Same(profile, Assert.Single(snapshots));
        Assert.Equal(2, profile.SampleIndex);
        Assert.Equal(4, profile.Points.Count);
        Assert.DoesNotContain(profile.Points, point => point.X == 3);
        Assert.Contains(messages, message => message.Contains("第 1 组 Right") && message.Contains("有效点不足"));
        Assert.Equal(postGrindingInspection ? 0 : MotorParameterDefinitions.MeasurementGrindingAngles.Count, result.Results.Count);
        Assert.Equal(4, plc.CountWrites(MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress, true));
        Assert.True(plc.DisconnectCalled);
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_TwoM60Triggers_PassesArchiveContexts()
    {
        var plcClient = new FakePlcClient(
            captureTriggerValues: new[] { true, false, true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("SN-LEFT", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("SN-RIGHT", PointCloudDeviceSide.Right)
        };
        var archiveContexts = new List<MeasurementPointCloudArchiveContext>();
        var service = new MeasurementParameterService(
            (ipAddress, port) => plcClient,
            () => devices,
            () => new PointCloudCaptureSettings(1.0, 10),
            (device, settings, archiveContext) =>
            {
                if (archiveContext != null)
                {
                    archiveContexts.Add(archiveContext);
                }

                return new[] { new RailProfilePoint(archiveContexts.Count, 1.0) };
            },
            (angles, representativePoints) =>
                new GrindDepthCalculationResult(
                    angles.Select(angle => new GrindDepthResult(angle, 0.1)).ToArray(),
                    representativePoints));

        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync("127.0.0.1", 502);

        Assert.Equal(1, result.SampleCount);
        Assert.Equal(2, archiveContexts.Count);
        Assert.Equal(1, archiveContexts[0].SampleIndex);
        Assert.Equal(1, archiveContexts[0].DeviceIndex);
        Assert.Equal("SN-LEFT", archiveContexts[0].SerialNumber);
        Assert.Equal(PointCloudDeviceSide.Left, archiveContexts[0].Side);
        Assert.Equal(1, archiveContexts[1].SampleIndex);
        Assert.Equal(2, archiveContexts[1].DeviceIndex);
        Assert.Equal("SN-RIGHT", archiveContexts[1].SerialNumber);
        Assert.Equal(PointCloudDeviceSide.Right, archiveContexts[1].Side);
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_KeepsRegularAverageAndGlobalMaximumDrop()
    {
        var plcClient = new FakePlcClient(
            captureTriggerValues: new[]
            {
                true, false, true, false, true, false, true
            });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("SN-LEFT", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("SN-RIGHT", PointCloudDeviceSide.Right)
        };
        int regularCalculationCount = 0;
        var defectAngleCalls = new List<(double Marker, int[] Angles)>();
        var service = new MeasurementParameterService(
            (ipAddress, port) => plcClient,
            configuredDeviceProvider: () => devices,
            captureSettingsProvider: () => new PointCloudCaptureSettings(1.0, 10),
            grindDepthCalculator: (angles, points) =>
            {
                regularCalculationCount++;
                double depth = regularCalculationCount == 1 ? 0.1 : 0.3;
                return new GrindDepthCalculationResult(
                    angles.Select(angle => new GrindDepthResult(angle, depth)).ToArray(),
                    points);
            },
            deviceAnalysisCapture: (device, settings, archiveContext) =>
            {
                int sampleIndex = archiveContext!.SampleIndex;
                double maximumDropDepth = device.Side == PointCloudDeviceSide.Left
                    ? (sampleIndex == 1 ? 1.0 : 3.0)
                    : (sampleIndex == 1 ? 0.5 : 2.0);
                double defectMarker = device.Side == PointCloudDeviceSide.Left
                    ? (sampleIndex == 1 ? 0.1 : 0.4)
                    : (sampleIndex == 1 ? 0.1 : 0.25);
                var maximumDropProfile = new MaximumDropProfileResult(
                    device.Side,
                    sampleIndex,
                    sampleIndex,
                    maximumDropDepth,
                    new[] { new RailProfilePoint(0.0, defectMarker) });
                return new PointCloudMedianSectionCaptureResult(
                    string.Empty,
                    new MedianSectionExtractionResult(
                        sampleIndex,
                        new[] { new RailProfilePoint(0.0, 0.0) }),
                    maximumDropProfile);
            },
            defectGrindDepthCalculator: (angles, profile) =>
            {
                defectAngleCalls.Add((profile.ProfilePoints[0].Y, angles.ToArray()));
                return angles.Select(angle => new GrindDepthResult(angle, profile.ProfilePoints[0].Y)).ToArray();
            });

        var published = new List<MeasurementRepresentativeProfile>();
        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync(
            "127.0.0.1",
            502, profileProgress: new ImmediateProgress<MeasurementRepresentativeProfile>(published.Add));

        MeasurementGrindingTimesResult zeroAngleResult =
            result.Results.Single(item => item.Angle == 0);
        Assert.Equal(2, result.SampleCount);
        Assert.Equal(new[] { 1, 2 }, published.Select(profile => profile.SampleIndex));
        Assert.Same(published[0], result.RepresentativeProfiles[0]);
        Assert.Same(published[1], result.RepresentativeProfiles[1]);
        Assert.Equal(new[] { 1, 2 }, result.RepresentativeProfiles.Select(profile => profile.SampleIndex));
        Assert.All(result.RepresentativeProfiles, profile => Assert.NotEmpty(profile.Points));
        Assert.Equal(0.2, zeroAngleResult.RegularAverageDepth, 6);
        Assert.Equal(0.4, zeroAngleResult.DefectDepth, 6);
        Assert.Equal(0.4, zeroAngleResult.FinalGrindDepth, 6);
        Assert.Equal(8, zeroAngleResult.GrindingTimes);
        Assert.NotNull(result.MaximumDropProfile);
        Assert.Equal(PointCloudDeviceSide.Left, result.MaximumDropProfile!.Side);
        Assert.Equal(2, result.MaximumDropProfile.SampleIndex);
        Assert.Equal(3.0, result.MaximumDropProfile.MaximumDropDepth, 6);
        (double Marker, int[] Angles) leftCall = defectAngleCalls.Single(call => call.Marker == 0.4);
        (double Marker, int[] Angles) rightCall = defectAngleCalls.Single(call => call.Marker == 0.25);
        Assert.All(leftCall.Angles, angle => Assert.True(angle >= 0));
        Assert.Contains(90, leftCall.Angles);
        Assert.DoesNotContain(-35, leftCall.Angles);
        Assert.All(rightCall.Angles, angle => Assert.True(angle <= 0));
        Assert.Contains(-35, rightCall.Angles);
        Assert.DoesNotContain(90, rightCall.Angles);
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_NoDropProfiles_CompletesWithZeroDefectDepth()
    {
        var plcClient = new FakePlcClient(
            captureTriggerValues: new[] { true, false, true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("SN-LEFT", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("SN-RIGHT", PointCloudDeviceSide.Right)
        };
        int defectCalculationCount = 0;
        var service = new MeasurementParameterService(
            (ipAddress, port) => plcClient,
            configuredDeviceProvider: () => devices,
            captureSettingsProvider: () => new PointCloudCaptureSettings(1.0, 10),
            grindDepthCalculator: (angles, points) =>
                new GrindDepthCalculationResult(
                    angles.Select(angle => new GrindDepthResult(angle, 0.2)).ToArray(),
                    points),
            deviceAnalysisCapture: (device, settings, archiveContext) =>
                new PointCloudMedianSectionCaptureResult(
                    string.Empty,
                    new MedianSectionExtractionResult(
                        archiveContext!.SampleIndex,
                        new[] { new RailProfilePoint(0.0, 0.0) }),
                    null),
            defectGrindDepthCalculator: (angles, points) =>
            {
                defectCalculationCount++;
                return angles.Select(angle => new GrindDepthResult(angle, 99.0)).ToArray();
            });

        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync(
            "127.0.0.1",
            502);

        MeasurementGrindingTimesResult zeroAngleResult =
            result.Results.Single(item => item.Angle == 0);
        Assert.Equal(0.0, zeroAngleResult.DefectDepth, 6);
        Assert.Equal(0.2, zeroAngleResult.FinalGrindDepth, 6);
        Assert.Equal(0, defectCalculationCount);
        Assert.Null(result.MaximumDropProfile);
    }

    [Theory]
    [InlineData(-0.25, false, 0)]
    [InlineData(-0.5, false, 2)]
    [InlineData(0.5, false, 2)]
    [InlineData(0, true, 0)]
    public async Task RunMeasurementWorkflowAsync_PostGrindingInspection_EvaluatesFreshPairedProfiles(
        double deviation, bool missingRight, int expectedOutside)
    {
        var plc = new FakePlcClient(new[] { true, false, true });
        var devices = new[]
        {
            new ConfiguredPointCloudDevice("L", PointCloudDeviceSide.Left),
            new ConfiguredPointCloudDevice("R", PointCloudDeviceSide.Right)
        };
        var service = new MeasurementParameterService((_, _) => plc, () => devices,
            () => new PointCloudCaptureSettings(1, 10),
            (device, _, _) => device.Side == PointCloudDeviceSide.Right && missingRight
                ? Array.Empty<RailProfilePoint>()
                : new[] { new RailProfilePoint(0, RailSurfaceService.RailSurfaceFun(0) + deviation),
                    new RailProfilePoint(1, RailSurfaceService.RailSurfaceFun(1)), new RailProfilePoint(90, 0) },
            (_, _) => throw new InvalidOperationException("复测不应计算计划打磨深度"));

        var messages = new List<string>();
        MeasurementGrindingWorkflowResult result = await service.RunMeasurementWorkflowAsync(
            "localhost", 502, new ImmediateProgress<string>(messages.Add), postGrindingInspection: true);
        Assert.Empty(result.Results);
        if (missingRight)
        {
            Assert.Equal(0, result.SampleCount);
            Assert.Equal(1, result.SkippedSampleCount);
            Assert.Empty(result.RepresentativeProfiles);
            Assert.Contains(messages, message => message.Contains("有效点不足"));
        }
        else
        {
            GrindingQualityResult row = GrindingQualityService.Evaluate(Assert.Single(result.RepresentativeProfiles), 0.25);
            Assert.Equal(4, row.ValidCount);
            Assert.Equal(6, row.TotalCount);
            Assert.Equal(deviation, row.WorstDeviation, 8);
            Assert.Equal(expectedOutside, row.OutsideCount);
            Assert.Equal(expectedOutside == 0 ? "合格" : "超差", row.Verdict);
        }
        Assert.Empty(plc.WrittenInt32Values);
        Assert.Equal(3, plc.WrittenCoilValues.Count);
    }

    [Fact]
    public async Task RunMeasurementWorkflowAsync_InspectionWhileGrinding_PreventsMeasurementStart()
    {
        var plc = new FakePlcClient { GrindingRunning = true };
        var service = new MeasurementParameterService((_, _) => plc,
            () => new[] { new ConfiguredPointCloudDevice("L", PointCloudDeviceSide.Left),
                new ConfiguredPointCloudDevice("R", PointCloudDeviceSide.Right) },
            () => new PointCloudCaptureSettings(1, 10));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunMeasurementWorkflowAsync("localhost", 502, postGrindingInspection: true));
        Assert.Empty(plc.WrittenCoilValues);
    }

    [Fact]
    public void MeasurementWorkflowAddresses_UseUpdatedM60M61M62Mapping()
    {
        Assert.Equal((ushort)8252, MotorParameterDefinitions.MeasurementProfileCaptureStartAddress);
        Assert.Equal((ushort)8253, MotorParameterDefinitions.MeasurementPositionCompletedAddress);
        Assert.Equal((ushort)8254, MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress);
        Assert.Equal((ushort)8257, MotorParameterDefinitions.MeasurementRunningAddress);
    }

    private sealed class FakePlcClient : IPlcClient
    {
        private readonly Queue<bool> _captureTriggerValues;
        private readonly Queue<bool>? _profileEndValues;
        private bool _profileEnded;
        private bool _measurementStarted;
        private bool _runningReported;

        public FakePlcClient(IEnumerable<bool>? captureTriggerValues = null, IEnumerable<bool>? profileEndValues = null)
        {
            _captureTriggerValues = new Queue<bool>(captureTriggerValues ?? Array.Empty<bool>());
            _profileEndValues = profileEndValues == null ? null : new Queue<bool>(profileEndValues);
        }

        public bool IsConnected => ConnectCalled;

        public bool ConnectCalled { get; private set; }
        public bool GrindingRunning { get; init; }
        public int StartupIdleReads { get; set; }

        public bool DisconnectCalled { get; private set; }

        public Dictionary<ushort, int> WrittenInt32Values { get; } = new();

        public List<(ushort Address, bool Value)> WrittenCoilValues { get; } = new();

        public Task ConnectAsync()
        {
            ConnectCalled = true;
            return Task.CompletedTask;
        }

        public void Disconnect()
        {
            DisconnectCalled = true;
        }

        public int ReadInt32(ushort startAddress)
        {
            throw new NotSupportedException();
        }

        public bool ReadSingleCoil(ushort coilAddress)
        {
            if (coilAddress == MotorParameterDefinitions.GrindingRunningAddress) return GrindingRunning;
            if (coilAddress == MotorParameterDefinitions.MeasurementRunningAddress)
            {
                if (!_measurementStarted) return false;
                if (StartupIdleReads > 0)
                {
                    StartupIdleReads--;
                    return false;
                }

                if (_runningReported) return _captureTriggerValues.Count > 0;
                _runningReported = true;
                return true;
            }

            if (coilAddress == MotorParameterDefinitions.MeasurementPositionCompletedAddress)
            {
                if (_profileEndValues != null) _profileEnded = _profileEndValues.Dequeue();
                return _profileEnded;
            }

            if (coilAddress == MotorParameterDefinitions.MeasurementProfileCaptureStartAddress)
            {
                bool trigger = _captureTriggerValues.Count > 0 && _captureTriggerValues.Dequeue();
                if (_profileEndValues == null) _profileEnded = trigger;
                return trigger;
            }

            throw new NotSupportedException();
        }

        public void WriteInt32(ushort startAddress, int value)
        {
            WrittenInt32Values[startAddress] = value;
        }

        public void WriteInt16(ushort address, short value)
        {
            throw new NotSupportedException();
        }

        public Task WriteSingleCoilAsync(ushort coilAddress, bool value)
        {
            if (coilAddress == MotorParameterDefinitions.MeasurementMotionStartAddress)
            {
                _measurementStarted = value;
            }

            if (coilAddress == MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress)
            {
                Assert.True(_profileEnded);
            }

            WrittenCoilValues.Add((coilAddress, value));
            return Task.CompletedTask;
        }

        public int CountWrites(ushort address, bool value)
        {
            return WrittenCoilValues.Count(item => item.Address == address && item.Value == value);
        }

        public void Dispose()
        {
        }
    }
}
