using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.UnitTests.Fixtures;

internal static class StyleProfileFixture
{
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
}
