using System;
using System.Collections.Generic;
using GrindCar.Models.Rail;
using GrindCar.Services.Measurement;

namespace GrindCar.Services.Rail;

public sealed record GrindingQualityResult(int SampleIndex, int ValidCount, int TotalCount,
    double WorstX, double WorstDeviation, int OutsideCount, double RootMeanSquareDeviation, double Score)
{
    public string Verdict => OutsideCount == 0 ? "合格" : "超差";
}

public static class GrindingQualityService
{
    // 两台廓形仪分别检查，避免仅凭其中一侧或单个横坐标作出评价。
    internal static bool HasProfileSpan(IReadOnlyList<RailProfilePoint> points)
    {
        double? firstX = null;
        foreach (RailProfilePoint point in points)
        {
            if (!double.IsFinite(point.Y) || !double.IsFinite(RailSurfaceService.RailSurfaceFun(point.X))) continue;
            if (firstX.HasValue && firstX.Value != point.X) return true;
            firstX = point.X;
        }
        return false;
    }

    public static GrindingQualityResult Evaluate(MeasurementRepresentativeProfile profile, double tolerance)
    {
        if (!double.IsFinite(tolerance) || tolerance <= 0)
            throw new ArgumentOutOfRangeException(nameof(tolerance), "允许偏差必须是有限正数。");

        int valid = 0;
        int outside = 0;
        double worstX = 0;
        double worstDeviation = 0;
        // 以当前最大偏差为尺度累加平方，避免大偏差平方溢出。
        double scaledSumOfSquares = 0;
        foreach (RailProfilePoint point in profile.Points)
        {
            double standardHeight = RailSurfaceService.RailSurfaceFun(point.X);
            double deviation = point.Y - standardHeight;
            if (!double.IsFinite(deviation)) continue;
            if (valid == 0 || Math.Abs(deviation) > Math.Abs(worstDeviation))
            {
                if (deviation != 0)
                {
                    double scale = worstDeviation / deviation;
                    scaledSumOfSquares *= scale * scale;
                }
                worstDeviation = deviation;
                worstX = point.X;
            }
            if (worstDeviation != 0)
            {
                double scaledDeviation = deviation / worstDeviation;
                scaledSumOfSquares += scaledDeviation * scaledDeviation;
            }
            valid++;
            if (point.Y < standardHeight - tolerance || point.Y > standardHeight + tolerance) outside++;
        }
        if (valid < 2)
            throw new InvalidOperationException($"第 {profile.SampleIndex} 组有效点不足，无法评价。");

        double rms = Math.Abs(worstDeviation) * Math.Sqrt(scaledSumOfSquares / valid);
        double score = Math.Max(0, 10 - 2 * (rms / tolerance));
        return new GrindingQualityResult(profile.SampleIndex, valid, profile.Points.Count, worstX, worstDeviation,
            outside, rms, score);
    }
}
