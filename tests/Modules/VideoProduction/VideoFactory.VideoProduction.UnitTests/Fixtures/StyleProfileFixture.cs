using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.UnitTests.Fixtures;

internal static class StyleProfileFixture
{
    internal static EditingRecipe CreateRecipe(IReadOnlyList<decimal> boundaries) =>
        EditingRecipe.Create(
            boundaries.Zip(boundaries.Skip(1), (start, end) => new RecipeShot(start, end)),
            Enumerable.Range(1, boundaries.Count - 2)
                .Select(index => new RecipeTransition(index, RecipeTransitionKind.Cut, 1)),
            new CaptionRecipe(
                0.1m,
                0.7m,
                0.8m,
                0.2m,
                0.04m,
                CaptionWeight.Bold,
                "#FFFFFF",
                "#000000",
                0.7m,
                CaptionBorder.None,
                CaptionCasing.AsSpoken,
                CaptionAnimationKind.None,
                2),
            new PaletteRecipe("#000000", "#FFFFFF", "#FF0000"),
            new HookRecipe(HookTreatment.ProductReveal, 30),
            [new RecipeEffect(RecipeEffectKind.None, 0m)],
            [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]);

    internal static StyleProfile Create(
        StyleMetric? targetLoudnessLufs = null,
        StyleMetric? maximumTruePeakDbtp = null,
        StyleCategory<MotionLevel>? motion = null,
        StyleCategory<PaletteStyle>? palette = null,
        StyleCategory<CaptionLayout>? captionLayout = null,
        StyleCategory<TransitionKind>? transition = null) => new(
        StyleProfileId.New(),
        StyleProfileRevisionId.New(),
        new PacingStyleProfile(
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown()),
        new SpeechStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
        new VisualStyleProfile(
            motion ?? new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            palette ?? new StyleCategory<PaletteStyle>(PaletteStyle.Unknown, 0m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(
            captionLayout ?? new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
        new TransitionStyleProfile(
            transition ?? new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m)),
        new AudioStyleProfile(
            targetLoudnessLufs ?? StyleMetric.Unknown(),
            maximumTruePeakDbtp ?? StyleMetric.Unknown()),
        [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]);

    internal static StyleProfile CreateV2() => new(
        StyleProfileId.New(),
        StyleProfileRevisionId.New(),
        new PacingStyleProfile(
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown()),
        new SpeechStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
        new VisualStyleProfile(
            new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Unknown, 0m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
        new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m)),
        new AudioStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown()),
        [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))],
        CreateRecipe([0m, 0.5m, 1m]));

    internal static StyleProfile CreateV3(
        ImmutableArray<ReferenceStyleShot>? shots = null,
        ReferenceStyleAnalysis? referenceAnalysis = null,
        PacingStyleProfile? pacing = null) => new(
        StyleProfileId.New(),
        StyleProfileRevisionId.New(),
        pacing ?? new PacingStyleProfile(
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown()),
        new SpeechStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
        new VisualStyleProfile(
            new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Neutral, 1m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
        new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Cut, 1m)),
        new AudioStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown()),
        [new StyleProfileProvenance("mimic", "0.4.0", new string('a', 64))],
        referenceAnalysis ?? new ReferenceStyleAnalysis(
            new ReferenceMediaMetadata(6_000, 1080, 1920, new FrameRate(30, 1)),
            shots ??
            [
                new ReferenceStyleShot(0m, 0.25m, ReferenceMotionCategory.Pan),
                new ReferenceStyleShot(0.25m, 1m, ReferenceMotionCategory.Zoom)
            ],
            StyleMetric.Known(120m, 1m),
            new ReferenceCaptionAvailability(
                ReferenceCaptionAvailabilityStatus.Unavailable,
                ReferenceCaptionUnavailableReason.WindowsOcrUnavailable)));
}
