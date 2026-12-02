using System;
using GrindCar.Models.Rail;
using GrindCar.Services;
using GrindCar.Services.Measurement;
using GrindCar.Services.Rail;
using Xunit;

namespace GrindCar.Tests;

public class GrindingQualityServiceTests
{
    [Theory]
    [InlineData(0, 10)]
    [InlineData(0.125, 9)]
    [InlineData(0.25, 8)]
    [InlineData(1.25, 0)]
    [InlineData(2, 0)]
    public void Evaluate_OppositeDeviations_ScoresByMagnitude(double deviation, double expectedScore)
    {
        var profile = new MeasurementRepresentativeProfile(1, new[]
        {
            new RailProfilePoint(-1, RailSurfaceService.RailSurfaceFun(-1) + deviation),
            new RailProfilePoint(1, RailSurfaceService.RailSurfaceFun(1) - deviation),
            new RailProfilePoint(90, 100), new RailProfilePoint(0, double.NaN)
        });
        GrindingQualityResult result = GrindingQualityService.Evaluate(profile, 0.25);
        Assert.Equal(deviation, result.RootMeanSquareDeviation, 10);
        Assert.Equal(expectedScore, result.Score, 10);
    }

    [Fact]
    public void Evaluate_OneOutsidePoint_CanScoreAboveEightWithFailedVerdict()
    {
        var profile = new MeasurementRepresentativeProfile(2, new[]
        {
            new RailProfilePoint(-1, RailSurfaceService.RailSurfaceFun(-1) + 0.125),
            new RailProfilePoint(0, RailSurfaceService.RailSurfaceFun(0)),
            new RailProfilePoint(1, RailSurfaceService.RailSurfaceFun(1) + 0.375)
        });
        GrindingQualityResult result = GrindingQualityService.Evaluate(profile, 0.25);
        double expectedRms = Math.Sqrt((0.125 * 0.125 + 0.375 * 0.375) / 3);
        Assert.Equal(expectedRms, result.RootMeanSquareDeviation, 10);
        Assert.True(result.Score > 8);
        Assert.Equal("超差", result.Verdict);
    }
}
