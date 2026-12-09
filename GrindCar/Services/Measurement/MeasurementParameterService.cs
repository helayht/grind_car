using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GrindCar.Definitions;
using GrindCar.Models.Measurement;
using GrindCar.Models.PointCloud;
using GrindCar.Models.Rail;
using GrindCar.Services.PointCloud;
using GrindCar.Services.Rail;
using GrindCar.Services.Rail.Core;

namespace GrindCar.Services.Measurement;

/// <summary>
/// 通过 Modbus 写入测量参数。
/// </summary>
public partial class MeasurementParameterService : IMeasurementParameterService
{
    private const byte DefaultUnitId = 1;
    private const int DefaultPollIntervalMs = 300;
    private const double GrindingTimesDepthStep = 0.05;
    private readonly Func<string, int, IPlcClient> _plcClientFactory;
    private readonly Func<IReadOnlyList<ConfiguredPointCloudDevice>> _configuredDeviceProvider;
    private readonly Func<PointCloudCaptureSettings> _captureSettingsProvider;
    private readonly Func<ConfiguredPointCloudDevice, PointCloudCaptureSettings, MeasurementPointCloudArchiveContext?, PointCloudMedianSectionCaptureResult>? _deviceAnalysisCapture;
    private readonly Func<IReadOnlyList<int>, IReadOnlyList<RailProfilePoint>, GrindDepthCalculationResult> _grindDepthCalculator;
    private readonly Func<IReadOnlyList<int>, MaximumDropProfileResult, IReadOnlyList<GrindDepthResult>> _defectGrindDepthCalculator;

    public MeasurementParameterService()
        : this(CreateDefaultPlcClient)
    {
    }

    internal MeasurementParameterService(
        Func<string, int, IPlcClient> plcClientFactory,
        Func<IReadOnlyList<ConfiguredPointCloudDevice>>? configuredDeviceProvider = null,
        Func<PointCloudCaptureSettings>? captureSettingsProvider = null,
        Func<ConfiguredPointCloudDevice, PointCloudCaptureSettings, MeasurementPointCloudArchiveContext?, IReadOnlyList<RailProfilePoint>>? representativePointCapture = null,
        Func<IReadOnlyList<int>, IReadOnlyList<RailProfilePoint>, GrindDepthCalculationResult>? grindDepthCalculator = null,
        Func<ConfiguredPointCloudDevice, PointCloudCaptureSettings, MeasurementPointCloudArchiveContext?, PointCloudMedianSectionCaptureResult>? deviceAnalysisCapture = null,
        Func<IReadOnlyList<int>, MaximumDropProfileResult, IReadOnlyList<GrindDepthResult>>? defectGrindDepthCalculator = null)
    {
        _plcClientFactory = plcClientFactory ?? throw new ArgumentNullException(nameof(plcClientFactory));
        _configuredDeviceProvider = configuredDeviceProvider ?? RepresentativeSectionCaptureService.GetAvailableConfiguredDevicesInOrder;
        _captureSettingsProvider = captureSettingsProvider ?? (() => new PointCloudCaptureSettingsStore().LoadRequired());
        if (deviceAnalysisCapture != null)
        {
            _deviceAnalysisCapture = deviceAnalysisCapture;
        }
        else if (representativePointCapture != null)
        {
            _deviceAnalysisCapture = (device, settings, archiveContext) =>
            {
                IReadOnlyList<RailProfilePoint> points =
                    representativePointCapture(device, settings, archiveContext);
                return new PointCloudMedianSectionCaptureResult(
                    string.Empty,
                    new MedianSectionExtractionResult(0.0, points));
            };
        }
        _grindDepthCalculator = grindDepthCalculator ?? RailSurfaceService.CalculateGrindDepths;
        _defectGrindDepthCalculator = defectGrindDepthCalculator ?? RailSurfaceService.CalculateDefectGrindDepths;
    }

    public static int CalculateGrindingTimes(double grindDepth)
    {
        if (double.IsNaN(grindDepth) || double.IsInfinity(grindDepth))
        {
            throw new InvalidOperationException("打磨深度必须是有效数字。");
        }

        if (grindDepth < 0)
        {
            throw new InvalidOperationException("打磨深度不能小于 0。");
        }

        return (int)Math.Ceiling(grindDepth / GrindingTimesDepthStep);
    }

    public async Task WriteMeasurementRangeAsync(string ipAddress, int port, double startPosition, double endPosition)
    {
        if (startPosition > endPosition)
        {
            throw new InvalidOperationException("测量起点位置不能大于测量终点位置。");
        }

        int startRawValue = MeasurementInputParser.ToScaledInt32(
            startPosition,
            MotorParameterDefinitions.MeasurementStartPositionScale,
            MotorParameterDefinitions.MeasurementStartPositionName);
        int endRawValue = MeasurementInputParser.ToScaledInt32(
            endPosition,
            MotorParameterDefinitions.MeasurementEndPositionScale,
            MotorParameterDefinitions.MeasurementEndPositionName);

        using IPlcClient plcClient = _plcClientFactory(ipAddress, port);
        await plcClient.ConnectAsync().ConfigureAwait(false);
        plcClient.WriteInt32(MotorParameterDefinitions.MeasurementStartPositionAddress, startRawValue);
        plcClient.WriteInt32(MotorParameterDefinitions.MeasurementEndPositionAddress, endRawValue);
        plcClient.Disconnect();
    }

    public async Task WriteGrindingRangeAsync(string ipAddress, int port, double startPosition, double endPosition)
    {
        if (startPosition > endPosition)
        {
            throw new InvalidOperationException("打磨起点位置不能大于打磨终点位置。");
        }

        int startRawValue = MeasurementInputParser.ToScaledInt32(
            startPosition,
            MotorParameterDefinitions.GrindingStartPositionScale,
            MotorParameterDefinitions.GrindingStartPositionName);
        int endRawValue = MeasurementInputParser.ToScaledInt32(
            endPosition,
            MotorParameterDefinitions.GrindingEndPositionScale,
            MotorParameterDefinitions.GrindingEndPositionName);

        using IPlcClient plcClient = _plcClientFactory(ipAddress, port);
        await plcClient.ConnectAsync().ConfigureAwait(false);
        plcClient.WriteInt32(MotorParameterDefinitions.GrindingStartPositionAddress, startRawValue);
        plcClient.WriteInt32(MotorParameterDefinitions.GrindingEndPositionAddress, endRawValue);
        plcClient.Disconnect();
    }

    public async Task StartMeasurementMotionAsync(string ipAddress, int port)
    {
        using IPlcClient plcClient = _plcClientFactory(ipAddress, port);
        await plcClient.ConnectAsync().ConfigureAwait(false);
        await plcClient.WriteSingleCoilAsync(MotorParameterDefinitions.MeasurementMotionStartAddress, true)
            .ConfigureAwait(false);
        plcClient.Disconnect();
    }

    public async Task StartGrindingMotionAsync(string ipAddress, int port)
    {
        using IPlcClient plcClient = _plcClientFactory(ipAddress, port);
        await plcClient.ConnectAsync().ConfigureAwait(false);
        await plcClient.WriteSingleCoilAsync(MotorParameterDefinitions.GrindingMotionStartAddress, true)
            .ConfigureAwait(false);
        plcClient.Disconnect();
    }

    public async Task WriteGrindingTimesAsync(
        string ipAddress,
        int port,
        IReadOnlyList<MeasurementGrindingTimesResult> results)
    {
        if (results.Count == 0)
        {
            throw new InvalidOperationException("没有可写入的打磨次数。");
        }

        int[] unsupportedAngles = results.Select(result => result.Angle)
            .Where(angle => !MotorParameterDefinitions.MeasurementGrindingTimesAddresses.ContainsKey(angle))
            .Distinct().ToArray();
        if (unsupportedAngles.Length > 0)
        {
            throw new InvalidOperationException(
                $"角度 {string.Join(", ", unsupportedAngles)} 未配置打磨次数写入地址，整批未写入 PLC，请调整角度后重试。");
        }

        using IPlcClient plcClient = _plcClientFactory(ipAddress, port);
        await plcClient.ConnectAsync().ConfigureAwait(false);

        for (int index = 0; index < results.Count; index++)
        {
            MeasurementGrindingTimesResult result = results[index];
            if (!MotorParameterDefinitions.MeasurementGrindingTimesAddresses.TryGetValue(result.Angle, out ushort address))
            {
                throw new InvalidOperationException($"角度 {result.Angle} 未配置打磨次数写入地址。");
            }

            plcClient.WriteInt32(address, result.GrindingTimes);
        }

        plcClient.Disconnect();
    }

    public async Task<MeasurementGrindingWorkflowResult> RunMeasurementWorkflowAsync(
        string ipAddress,
        int port,
        IProgress<string>? progress = null,
        Action? measurementEnded = null,
        CancellationToken cancellationToken = default,
        IProgress<MeasurementWorkflowStage>? stageProgress = null,
        IProgress<MeasurementRepresentativeProfile>? profileProgress = null,
        bool postGrindingInspection = false)
    {
        IReadOnlyList<int> angles = MotorParameterDefinitions.MeasurementGrindingAngles;
        PointCloudCaptureSettings captureSettings = _captureSettingsProvider();
        IReadOnlyList<ConfiguredPointCloudDevice> configuredDevices = _configuredDeviceProvider();
        if (configuredDevices.Count != 2)
        {
            throw new InvalidOperationException(
                $"当前测量流程要求配置 2 台廓形仪，实际配置 {configuredDevices.Count.ToString(CultureInfo.InvariantCulture)} 台。");
        }

        var depthAccumulatorMap = CreateDepthAccumulatorMap(angles);
        var pendingRepresentativePoints = new List<RailProfilePoint>();
        var representativeProfiles = new List<MeasurementRepresentativeProfile>();
        MaximumDropProfileResult? pendingLeftDropProfile = null;
        MaximumDropProfileResult? pendingRightDropProfile = null;
        MaximumDropProfileResult? maximumLeftDropProfile = null;
        MaximumDropProfileResult? maximumRightDropProfile = null;
        int nextDeviceIndex = 0;
        bool skipCurrentSample = false;
        int skippedSampleCount = 0;

        using IPlcClient plcClient = _plcClientFactory(ipAddress, port);
        await plcClient.ConnectAsync().ConfigureAwait(false);

        if (postGrindingInspection &&
            (plcClient.ReadSingleCoil(MotorParameterDefinitions.GrindingRunningAddress) ||
             plcClient.ReadSingleCoil(MotorParameterDefinitions.MeasurementRunningAddress)))
        {
            throw new InvalidOperationException("设备正在运行，请在打磨和测量停止后启动复测。");
        }

        Report(progress, "已连接 PLC，准备启动测量运行。");
        await plcClient.WriteSingleCoilAsync(MotorParameterDefinitions.MeasurementMotionStartAddress, true)
            .ConfigureAwait(false);
        Report(progress, "已写入测量运行启动信号，等待 PLC 确认运行（M65=1）。");
        stageProgress?.Report(MeasurementWorkflowStage.Positioning);

        while (!plcClient.ReadSingleCoil(MotorParameterDefinitions.MeasurementRunningAddress))
        {
            await Task.Delay(DefaultPollIntervalMs, cancellationToken).ConfigureAwait(false);
        }

        Report(progress, "PLC 已确认运行（M65=1），等待首台廓形仪触发（M60 上升沿）。");
        int sampleCount = 0;
        bool waitingForProfileReset = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!plcClient.ReadSingleCoil(MotorParameterDefinitions.MeasurementRunningAddress))
            {
                measurementEnded?.Invoke();
                Report(progress, postGrindingInspection ? "PLC 测量运行结束（M65=0），正在汇总复测廓形。" : "PLC 测量运行结束（M65=0），开始汇总打磨深度。");
                stageProgress?.Report(MeasurementWorkflowStage.Calculating);
                break;
            }

            bool captureTrigger = plcClient.ReadSingleCoil(MotorParameterDefinitions.MeasurementProfileCaptureStartAddress);
            if (waitingForProfileReset || !captureTrigger)
            {
                if (waitingForProfileReset && !captureTrigger &&
                    !plcClient.ReadSingleCoil(MotorParameterDefinitions.MeasurementPositionCompletedAddress))
                {
                    waitingForProfileReset = false;
                }

                await Task.Delay(DefaultPollIntervalMs, cancellationToken).ConfigureAwait(false);
                continue;
            }

            ConfiguredPointCloudDevice device = configuredDevices[nextDeviceIndex];
            stageProgress?.Report(MeasurementWorkflowStage.Capturing);
            Report(
                progress,
                $"检测到 M60 上升沿，正在采集第 {nextDeviceIndex + 1} 台廓形仪 ({device.Side})，等待 M61=1 结束本台测量。");

            int sampleIndex = sampleCount + skippedSampleCount + 1;
            var archiveContext = new MeasurementPointCloudArchiveContext(
                sampleIndex,
                nextDeviceIndex + 1,
                device.SerialNumber,
                device.Side,
                progress);
            bool currentProfileEnded = false;
            bool ReadCurrentProfileEnd()
            {
                cancellationToken.ThrowIfCancellationRequested();
                currentProfileEnded = plcClient.ReadSingleCoil(MotorParameterDefinitions.MeasurementPositionCompletedAddress);
                return currentProfileEnded;
            }

            try
            {
                PointCloudMedianSectionCaptureResult deviceAnalysis = await Task.Run(
                    () => _deviceAnalysisCapture != null
                        ? _deviceAnalysisCapture(device, captureSettings, archiveContext)
                        : PointCloudMedianSectionCaptureService.CaptureMeasurementProfile(
                            device.SerialNumber, device.Side, captureSettings, archiveContext, ReadCurrentProfileEnd,
                            DefaultPollIntervalMs),
                    cancellationToken).ConfigureAwait(false);
                IReadOnlyList<RailProfilePoint> devicePoints = deviceAnalysis.ExtractionResult.ProfilePoints;
                if (devicePoints.Count == 0 ||
                    (postGrindingInspection && !GrindingQualityService.HasProfileSpan(devicePoints)))
                {
                    throw new RepresentativeProfileExtractionException("代表截面的有效点不足。");
                }

                pendingRepresentativePoints.AddRange(devicePoints);
                if (!postGrindingInspection && deviceAnalysis.MaximumDropProfile != null)
                {
                    if (device.Side == PointCloudDeviceSide.Left)
                    {
                        pendingLeftDropProfile = MaximumDropProfileService.SelectDeeper(
                            pendingLeftDropProfile,
                            deviceAnalysis.MaximumDropProfile);
                    }
                    else
                    {
                        pendingRightDropProfile = MaximumDropProfileService.SelectDeeper(
                            pendingRightDropProfile,
                            deviceAnalysis.MaximumDropProfile);
                    }
                }
            }
            catch (RepresentativeProfileExtractionException ex)
            {
                skipCurrentSample = true;
                Report(progress, $"提示：第 {sampleIndex} 组 {device.Side} 廓形仪（{device.SerialNumber}）：{ex.Message} 本组将跳过，继续测量。");
            }

            while (!currentProfileEnded && !ReadCurrentProfileEnd())
            {
                await Task.Delay(DefaultPollIntervalMs, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await plcClient.WriteSingleCoilAsync(MotorParameterDefinitions.MeasurementCurrentProfileCompletedAddress, true)
                .ConfigureAwait(false);
            Report(progress, $"第 {nextDeviceIndex + 1} 台廓形仪已收到结束信号（M61=1），完成处理并写入 M62=1。");
            waitingForProfileReset = true;

            nextDeviceIndex++;
            if (nextDeviceIndex < configuredDevices.Count)
            {
                continue;
            }

            if (!postGrindingInspection && !skipCurrentSample)
            {
                Report(progress, $"两台廓形仪测量完成，正在计算第 {sampleIndex} 组打磨深度。");
                stageProgress?.Report(MeasurementWorkflowStage.Calculating);
                GrindDepthCalculationResult? calculationResult = null;
                try
                {
                    calculationResult = _grindDepthCalculator(angles, pendingRepresentativePoints);
                }
                catch (InvalidOperationException ex)
                {
                    skipCurrentSample = true;
                    Report(progress, $"提示：第 {sampleIndex} 组打磨深度无法计算：{ex.Message} 已跳过本组，继续测量。");
                }

                if (calculationResult != null)
                {
                    AccumulateSingleMeasurement(depthAccumulatorMap, calculationResult.Results);
                }
            }

            if (skipCurrentSample)
            {
                skippedSampleCount++;
            }
            else
            {
                if (pendingLeftDropProfile != null)
                {
                    maximumLeftDropProfile = MaximumDropProfileService.SelectDeeper(
                        maximumLeftDropProfile,
                        pendingLeftDropProfile);
                }

                if (pendingRightDropProfile != null)
                {
                    maximumRightDropProfile = MaximumDropProfileService.SelectDeeper(
                        maximumRightDropProfile,
                        pendingRightDropProfile);
                }

                sampleCount++;
                var profile = new MeasurementRepresentativeProfile(sampleIndex, pendingRepresentativePoints);
                representativeProfiles.Add(profile);
                try { profileProgress?.Report(profile); }
                catch (Exception ex) { Report(progress, $"首页廓形通知失败：{ex.Message}"); }
                Report(progress, $"第 {sampleIndex} 组测量完成。");
            }

            pendingRepresentativePoints.Clear();
            pendingLeftDropProfile = null;
            pendingRightDropProfile = null;
            nextDeviceIndex = 0;
            skipCurrentSample = false;
            stageProgress?.Report(MeasurementWorkflowStage.Capturing);
        }

        if (nextDeviceIndex != 0)
        {
            Report(progress, $"提示：第 {sampleCount + skippedSampleCount + 1} 组缺少另一侧测量数据，已跳过。");
            skippedSampleCount++;
        }

        if (sampleCount == 0)
        {
            Report(progress, "提示：测量运行已结束，没有可用的完整测量结果。");
        }

        if (postGrindingInspection || sampleCount == 0)
        {
            plcClient.Disconnect();
            return new MeasurementGrindingWorkflowResult(sampleCount, Array.Empty<MeasurementGrindingTimesResult>(),
                null, representativeProfiles) { SkippedSampleCount = skippedSampleCount };
        }

        MaximumDropProfileResult? globalMaximumDropProfile = ResolveGlobalMaximumDropProfile(
            maximumLeftDropProfile,
            maximumRightDropProfile);

        IReadOnlyList<MeasurementGrindingTimesResult> summaryResults;
        try
        {
            summaryResults = CalculateSummaryResults(
                depthAccumulatorMap, sampleCount, angles, maximumLeftDropProfile, maximumRightDropProfile);
            Report(progress, $"打磨深度汇总完成，共得到 {summaryResults.Count.ToString(CultureInfo.InvariantCulture)} 个角度。");
        }
        catch (InvalidOperationException ex)
        {
            Report(progress, $"提示：无法汇总打磨深度：{ex.Message}");
            summaryResults = Array.Empty<MeasurementGrindingTimesResult>();
        }

        plcClient.Disconnect();
        return new MeasurementGrindingWorkflowResult(
            sampleCount,
            summaryResults,
            globalMaximumDropProfile,
            representativeProfiles) { SkippedSampleCount = skippedSampleCount };
    }

    private static Dictionary<int, DepthAccumulator> CreateDepthAccumulatorMap(IReadOnlyList<int> angles)
    {
        var accumulatorMap = new Dictionary<int, DepthAccumulator>(angles.Count);
        for (int index = 0; index < angles.Count; index++)
        {
            int angle = angles[index];
            accumulatorMap[angle] = new DepthAccumulator();
        }

        return accumulatorMap;
    }

    private static void AccumulateSingleMeasurement(
        IDictionary<int, DepthAccumulator> depthAccumulatorMap,
        IReadOnlyList<GrindDepthResult> singleMeasurementResults)
    {
        for (int index = 0; index < singleMeasurementResults.Count; index++)
        {
            GrindDepthResult result = singleMeasurementResults[index];
            if (!depthAccumulatorMap.TryGetValue(result.Angle, out DepthAccumulator? accumulator))
            {
                throw new InvalidOperationException($"单次测量结果中存在未配置角度：{result.Angle}");
            }

            accumulator.Add(result.GrindDepth);
        }
    }

    private IReadOnlyList<MeasurementGrindingTimesResult> CalculateSummaryResults(
        IReadOnlyDictionary<int, DepthAccumulator> depthAccumulatorMap,
        int sampleCount,
        IReadOnlyList<int> angles,
        MaximumDropProfileResult? maximumLeftDropProfile,
        MaximumDropProfileResult? maximumRightDropProfile)
    {
        var results = new List<MeasurementGrindingTimesResult>(angles.Count);
        IReadOnlyDictionary<int, double> leftDefectDepthMap = CalculateDefectDepthMap(
            angles,
            maximumLeftDropProfile);
        IReadOnlyDictionary<int, double> rightDefectDepthMap = CalculateDefectDepthMap(
            angles,
            maximumRightDropProfile);

        for (int index = 0; index < angles.Count; index++)
        {
            int angle = angles[index];
            if (!depthAccumulatorMap.TryGetValue(angle, out DepthAccumulator? accumulator))
            {
                throw new InvalidOperationException($"角度 {angle} 缺少累计信息。");
            }

            if (accumulator.Count == 0)
            {
                throw new InvalidOperationException($"角度 {angle} 未采集到有效测量值。");
            }

            double averageDepth = accumulator.SumDepth / accumulator.Count;
            double defectDepth = Math.Max(
                leftDefectDepthMap[angle],
                rightDefectDepthMap[angle]);
            double finalDepth = Math.Max(averageDepth, defectDepth);
            int grindingTimes = CalculateGrindingTimes(finalDepth);
            results.Add(new MeasurementGrindingTimesResult(
                angle,
                averageDepth,
                defectDepth,
                finalDepth,
                grindingTimes));
        }

        if (sampleCount <= 0)
        {
            throw new InvalidOperationException("累计测量次数无效。");
        }

        return results;
    }

    private IReadOnlyDictionary<int, double> CalculateDefectDepthMap(
        IReadOnlyList<int> angles,
        MaximumDropProfileResult? maximumDropProfile)
    {
        var depthMap = new Dictionary<int, double>(angles.Count);
        var applicableAngles = new List<int>();
        for (int index = 0; index < angles.Count; index++)
        {
            int angle = angles[index];
            depthMap[angle] = 0.0;
            if (maximumDropProfile != null &&
                RailSurfaceService.IsDefectAngleApplicable(maximumDropProfile.Side, angle))
            {
                applicableAngles.Add(angle);
            }
        }

        if (maximumDropProfile == null || applicableAngles.Count == 0)
        {
            return depthMap;
        }

        IReadOnlyList<GrindDepthResult> results = _defectGrindDepthCalculator(
            applicableAngles,
            maximumDropProfile);
        var calculatedAngles = new HashSet<int>();
        for (int index = 0; index < results.Count; index++)
        {
            depthMap[results[index].Angle] = results[index].GrindDepth;
            calculatedAngles.Add(results[index].Angle);
        }

        for (int index = 0; index < applicableAngles.Count; index++)
        {
            if (!calculatedAngles.Contains(applicableAngles[index]))
            {
                throw new InvalidOperationException($"掉块打磨深度结果缺少角度 {applicableAngles[index]}。");
            }
        }

        return depthMap;
    }

    private static MaximumDropProfileResult? ResolveGlobalMaximumDropProfile(
        MaximumDropProfileResult? left,
        MaximumDropProfileResult? right)
    {
        if (left == null)
        {
            return right;
        }

        if (right == null)
        {
            return left;
        }

        return left.MaximumDropDepth >= right.MaximumDropDepth ? left : right;
    }

    private static void Report(IProgress<string>? progress, string message)
    {
        progress?.Report(message);
    }

    private static IPlcClient CreateDefaultPlcClient(string ipAddress, int port)
    {
        return new PlcModbusCommunicator(ipAddress, port, DefaultUnitId);
    }

    private sealed class DepthAccumulator
    {
        public int Count { get; private set; }

        public double SumDepth { get; private set; }

        public void Add(double depth)
        {
            SumDepth += depth;
            Count++;
        }
    }
}
