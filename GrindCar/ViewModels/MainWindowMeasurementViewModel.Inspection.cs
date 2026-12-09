using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using GrindCar.Services.Measurement;
using GrindCar.Services.Rail;

namespace GrindCar.ViewModels;

public partial class MainWindowMeasurementViewModel
{
    public string InspectionToleranceText { get; set; } = string.Empty;
    public string InspectionSummary { get; private set; } = "等待磨后复测";
    public IReadOnlyList<GrindingQualityResult> InspectionResults { get; private set; } = Array.Empty<GrindingQualityResult>();

    public async Task InspectAfterGrindingAsync()
    {
        if (!CanOperate) return;
        double tolerance = MeasurementInputParser.ParsePositiveDouble(InspectionToleranceText, "允许偏差");
        string profileName = GetProfileTypeDisplayName(SelectedProfileType);
        SetWorkflowActive(true);
        InspectionResults = Array.Empty<GrindingQualityResult>();
        InspectionSummary = $"正在复测 · {profileName} · 允许偏差 ±{tolerance} mm";
        OnPropertyChanged(nameof(InspectionResults));
        OnPropertyChanged(nameof(InspectionSummary));
        try
        {
            MeasurementGrindingWorkflowResult capture = await CaptureProfilesAsync(true);
            var results = capture.RepresentativeProfiles.Select(profile => GrindingQualityService.Evaluate(profile, tolerance)).ToArray();
            if (results.Length != capture.SampleCount)
                throw new InvalidOperationException("本次复测缺少完整的代表廓形。");

            if (results.Length == 0)
            {
                InspectionSummary = "提示：复测已结束，无可评价的完整廓形。";
                if (capture.SkippedSampleCount > 0)
                    InspectionSummary += $"已跳过 {capture.SkippedSampleCount} 组。";
                StatusMessage = InspectionSummary;
                Activity.CompleteMeasurement("复测已结束，无可评价廓形");
                return;
            }

            int failed = results.Count(result => result.OutsideCount > 0);
            double batchScore = results.Min(result => result.Score);
            string lowestGroups = string.Join("、", results.Where(result => result.Score == batchScore)
                .Select(result => result.SampleIndex));
            InspectionResults = results;
            InspectionSummary = $"最低分：第 {lowestGroups} 组 · " +
                $"{(failed == 0 ? "有效组均合格" : "有效组有超差")} · {profileName} · 允许偏差 ±{tolerance} mm · 有效 {results.Length} 组，{failed} 组超差";
            if (capture.SkippedSampleCount > 0)
                InspectionSummary += $"，跳过 {capture.SkippedSampleCount} 组";
            StatusMessage = $"磨后廓形评价：{InspectionSummary}";
            Activity.CompleteInspection();
        }
        catch (Exception ex)
        {
            InspectionSummary = $"无法评价：{ex.Message}";
            SetErrorStatus(InspectionSummary);
        }
        finally
        {
            OnPropertyChanged(nameof(InspectionResults));
            OnPropertyChanged(nameof(InspectionSummary));
            SetWorkflowActive(false);
        }
    }
}
