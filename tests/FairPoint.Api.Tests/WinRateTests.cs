using FairPoint.Api.Domain;

namespace FairPoint.Api.Tests;

public class WinRateTests
{
    [Fact]
    public void ShareOfCombinedScore() =>
        Assert.Equal((81, 19, false), WinRate.Compute([9, 8, 8, 9], [2, 2, 2, 2]));

    [Fact]
    public void GapUnderFivePointsIsDraw() =>
        Assert.True(WinRate.Compute([7, 7, 7, 7], [6, 6, 6, 6]).Draw);

    [Fact]
    public void RejectsOutOfRangeScores() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => WinRate.Compute([11, 0, 0, 0], [0, 0, 0, 0]));
}
