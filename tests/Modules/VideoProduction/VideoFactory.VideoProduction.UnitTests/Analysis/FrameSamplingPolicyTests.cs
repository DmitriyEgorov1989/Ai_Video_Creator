using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.UnitTests.Analysis;

public sealed class FrameSamplingPolicyTests
{
    [Fact]
    public void LongSingleSceneKeepsTemporalCoverageAndMeasuredInterestingMomentWithinBudget()
    {
        var frames = new FrameSamplingPolicy().Select(60_000_000, [new MasterRange(0, 60_000_000)], [41_000_000], 8);
        Assert.Equal(8, frames.Count);
        Assert.Contains(0L, frames);
        Assert.Contains(41_000_000L, frames);
        Assert.Contains(59_900_000L, frames);
        Assert.Equal(frames.Order().Distinct().ToArray(), frames.ToArray());
        Assert.All(frames, time => Assert.InRange(time, 0, 59_999_999));
    }

    [Fact]
    public void ShortSceneIsRepresentedEvenWhenUniformSamplingWouldMissIt()
    {
        var frames = new FrameSamplingPolicy().Select(60_000_000,
            [new MasterRange(0, 1_000_000), new MasterRange(1_000_000, 2_000_000),
                new MasterRange(2_000_000, 60_000_000)], [], 8);

        Assert.Contains(1_500_000L, frames);
        Assert.Equal(8, frames.Count);
    }

    [Fact]
    public void ClusteredInterestingMomentsDoNotConsumeTemporalCoverageBudget()
    {
        var frames = new FrameSamplingPolicy().Select(60_000_000, [],
            [1_000_000, 1_100_000, 1_200_000, 1_300_000, 1_400_000, 1_500_000, 1_600_000], 8);

        Assert.Equal(8, frames.Count);
        Assert.Contains(frames, time => time >= 20_000_000 && time <= 40_000_000);
        Assert.Contains(frames, time => time >= 40_000_000 && time <= 55_000_000);
    }

    [Theory]
    [InlineData(0, 8, 0)]
    [InlineData(-1, 8, 0)]
    [InlineData(60_000_000, 0, 0)]
    [InlineData(60_000_000, -1, 0)]
    [InlineData(60_000_000, 1, 1)]
    [InlineData(1, 8, 1)]
    public void EmptyInputAndSmallBudgetsStayBounded(long duration, int budget, int expectedCount)
    {
        var frames = new FrameSamplingPolicy().Select(duration, [], [], budget);
        Assert.Equal(expectedCount, frames.Count);
        if (expectedCount > 0)
            Assert.Equal(0L, frames[0]);
    }

    [Fact]
    public void CandidateOrderDuplicatesAndOutOfBoundsValuesDoNotChangeSelection()
    {
        var policy = new FrameSamplingPolicy();
        var expected = policy.Select(60_000_000, [], [41_000_000], 8);
        var actual = policy.Select(60_000_000,
            [default, new MasterRange(60_000_000, 70_000_000)],
            [60_000_000, 41_000_000, -1, 41_000_000], 8);

        Assert.Equal(expected, actual);
    }
}
