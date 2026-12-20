using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleSimilarityCalculatorTests
{
    [Fact]
    public void IdenticalSpeechOnlyClipsScoreApplicableMetricsWithoutRewardingMissingData()
    {
        ReferenceStyleAnalysis source = CreateAnalysis(10_000, 100m,
            new ReferenceStyleShot(0m, 0.4m, ReferenceMotionCategory.Static),
            new ReferenceStyleShot(0.4m, 1m, ReferenceMotionCategory.Pan));
        ReferenceStyleAnalysis analysis = new(source.Metadata, source.Shots, StyleMetric.Unknown(), source.Captions);

        StyleSimilarityResult result = StyleSimilarityCalculator.Calculate(analysis, analysis);

        Assert.Equal(100m, result.Score);
        Assert.Equal(0.571428571429m, result.CoverageFraction);
        Assert.Equal(0m, result.BeatsPerMinute.ScoreFraction);
        Assert.Equal(0m, result.Captions.ScoreFraction);
    }

    [Fact]
    public void CalculateNormalizesTimingAndDoesNotRewardUnavailableOcr()
    {
        ReferenceStyleAnalysis reference = CreateAnalysis(
            durationMilliseconds: 10_000,
            bpm: 100m,
            new ReferenceStyleShot(0m, 0.4m, ReferenceMotionCategory.Static),
            new ReferenceStyleShot(0.4m, 1m, ReferenceMotionCategory.Pan));
        ReferenceStyleAnalysis rendered = CreateAnalysis(
            durationMilliseconds: 20_000,
            bpm: 110m,
            new ReferenceStyleShot(0m, 0.5m, ReferenceMotionCategory.Static),
            new ReferenceStyleShot(0.5m, 1m, ReferenceMotionCategory.Zoom));

        StyleSimilarityResult result = StyleSimilarityCalculator.Calculate(reference, rendered);

        Assert.Equal(0.1m, result.CutTiming.NormalizedMeanAbsoluteError);
        Assert.Equal(6m, result.CutTiming.MeanAbsoluteErrorSeconds);
        Assert.Equal(0.208333333333m, result.ShotDuration.MeanRelativeError);
        Assert.Equal(1m, result.HardCutBoundaries.MatchFraction);
        Assert.Equal(StyleSimilarityMetricStatus.Skipped, result.Transitions.Status);
        Assert.Equal(0.5m, result.Motion.MatchFraction);
        Assert.Equal(10m, result.BeatsPerMinute.AbsoluteError);
        Assert.Equal(StyleSimilarityMetricStatus.Skipped, result.Captions.Status);
        Assert.Equal(StyleSimilaritySkipReason.ReferenceMetricUnavailable, result.Captions.SkipReason);
        Assert.Equal(0.714285714286m, result.CoverageFraction);
        Assert.Equal(81.833333333340m, result.Score);
    }

    [Fact]
    public void CalculateMonotonicallyAlignsShotsAfterAnInsertion()
    {
        ReferenceStyleAnalysis reference = CreateAnalysis(
            durationMilliseconds: 10_000,
            bpm: 100m,
            new ReferenceStyleShot(0m, 0.3m, ReferenceMotionCategory.Static),
            new ReferenceStyleShot(0.3m, 0.6m, ReferenceMotionCategory.Pan),
            new ReferenceStyleShot(0.6m, 1m, ReferenceMotionCategory.Zoom));
        ReferenceStyleAnalysis rendered = CreateAnalysis(
            durationMilliseconds: 10_000,
            bpm: 100m,
            new ReferenceStyleShot(0m, 0.3m, ReferenceMotionCategory.Static),
            new ReferenceStyleShot(0.3m, 0.4m, ReferenceMotionCategory.Unknown),
            new ReferenceStyleShot(0.4m, 0.6m, ReferenceMotionCategory.Pan),
            new ReferenceStyleShot(0.6m, 1m, ReferenceMotionCategory.Zoom));

        StyleSimilarityResult result = StyleSimilarityCalculator.Calculate(reference, rendered);

        Assert.Equal(3, result.ShotDuration.ComparedShotCount);
        Assert.Equal(1, result.ShotDuration.UnmatchedShotCount);
        Assert.Equal(1m, result.Motion.MatchFraction);
        Assert.Equal(3, result.Motion.MatchedCount);
    }

    private static ReferenceStyleAnalysis CreateAnalysis(
        long durationMilliseconds,
        decimal bpm,
        params ReferenceStyleShot[] shots) =>
        new(
            new ReferenceMediaMetadata(durationMilliseconds, 1080, 1920, new(30, 1)),
            shots.ToImmutableArray(),
            StyleMetric.Known(bpm, 1m),
            new ReferenceCaptionAvailability(
                ReferenceCaptionAvailabilityStatus.Unavailable,
                ReferenceCaptionUnavailableReason.WindowsOcrUnavailable));
}
