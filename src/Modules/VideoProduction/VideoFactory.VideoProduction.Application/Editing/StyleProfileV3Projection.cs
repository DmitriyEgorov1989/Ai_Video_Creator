using System.Collections.Immutable;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Application.Editing;

internal static class StyleProfileV3Projection
{
    internal const int ProjectionVersion = 1;

    internal static StyleExecutionProjection Create(StyleProfile profile, EditPlan plan, bool preserveSourceTiming = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(plan);
        ReferenceStyleAnalysis analysis = profile.ReferenceAnalysis
            ?? throw new ArgumentException("Style Profile V3 reference analysis is required.", nameof(profile));

        var sourceShots = preserveSourceTiming
            ? plan.Video.Clips.Select(clip => new ReferenceStyleShot(
                clip.Output.StartFrame / (decimal)plan.Output.DurationFrames,
                clip.Output.EndFrame / (decimal)plan.Output.DurationFrames, ReferenceMotionCategory.Static)).ToArray()
            : analysis.Shots.ToArray();
        if (plan.Output.DurationFrames < sourceShots.Length)
        {
            throw new PlanConstructionException(
                "planning.style_source_insufficient",
                "The output duration is too short to project every reference shot without an empty interval.");
        }

        EnsureSourceMaterialIsNotRepeated(plan);
        List<StyleExecutionShot> shots = [];
        List<int> hardCuts = [];
        List<EditingDecisionReason> fallbacks = [];
        if (preserveSourceTiming)
            fallbacks.Add(new("style.source_continuity", "Source order and timing take precedence over reference shot rhythm and motion."));
        int startFrame = 0;
        for (int index = 0; index < sourceShots.Length; index++)
        {
            ReferenceStyleShot source = sourceShots[index];
            int endFrame = index == sourceShots.Length - 1
                ? plan.Output.DurationFrames
                : (int)decimal.Round(
                    source.EndFraction * plan.Output.DurationFrames,
                    0,
                    MidpointRounding.AwayFromZero);
            if (endFrame <= startFrame)
            {
                throw new PlanConstructionException(
                    "planning.style_source_insufficient",
                    "Reference shot rhythm cannot be represented at the output frame rate.");
            }

            StyleMotionPreset preset = ToPreset(source.Motion);
            if (source.Motion == ReferenceMotionCategory.Unknown)
            {
                fallbacks.Add(new EditingDecisionReason(
                    "style.motion_measurement_unknown",
                    $"Reference shot {index} has no measured motion; static crop is used."));
            }
            OutputRange output = new(startFrame, endFrame);
            shots.Add(new StyleExecutionShot(output, preset, CreateMotionKeyframes(output, preset)));
            if (endFrame < plan.Output.DurationFrames) hardCuts.Add(endFrame);
            startFrame = endFrame;
        }

        if (analysis.Captions.Status == ReferenceCaptionAvailabilityStatus.Unavailable
            && profile.CaptionAppearance?.OwnerApproval is null
            && profile.CaptionAppearance is not { ConfidenceFraction: >= StyleProfileProjection.MinimumConfidenceFraction })
        {
            fallbacks.Add(new EditingDecisionReason(
                "style.caption_measurement_unavailable",
                $"Reference caption measurement is unavailable: {analysis.Captions.Reason}."));
        }
        if (profile.CaptionAppearance is { FontIsApproximate: true } appearance
            && (appearance.OwnerApproval is not null || appearance.ConfidenceFraction >= StyleProfileProjection.MinimumConfidenceFraction))
            fallbacks.Add(new EditingDecisionReason("style.caption_font_approximate", "The caption font is a bounded visual approximation."));

        TransitionKind transitionKind = profile.Transitions.DominantKind.Value;
        int transitionDuration = transitionKind == TransitionKind.Cut ? 0 : 6;
        ImmutableArray<StyleExecutionTransition> transitions =
        [.. hardCuts.Select(frame => new StyleExecutionTransition(
            frame,
            transitionKind,
            transitionDuration,
            transitionKind == TransitionKind.Wipe ? StyleTransitionDirection.Left : StyleTransitionDirection.None))];

        return new StyleExecutionProjection(
            ProjectionVersion,
            profile.Fingerprint,
            [.. hardCuts],
            [.. shots],
            transitions,
            [.. fallbacks]);
    }

    private static void EnsureSourceMaterialIsNotRepeated(EditPlan plan)
    {
        foreach (IGrouping<string, VideoClip> source in plan.Video.Clips.GroupBy(
                     clip => clip.Mapping.MasterAssetId.ToString(),
                     StringComparer.Ordinal))
        {
            long previousEnd = -1;
            foreach (VideoClip clip in source.OrderBy(clip => clip.Mapping.Master.StartMicroseconds))
            {
                if (clip.Mapping.Master.StartMicroseconds < previousEnd)
                {
                    throw new PlanConstructionException(
                        "planning.style_source_insufficient",
                        "Available source material would require a repeated source interval.");
                }
                previousEnd = clip.Mapping.Master.EndMicroseconds;
            }
        }

        decimal requiredMicroseconds = plan.Output.DurationFrames
            * 1_000_000m
            * plan.Output.FrameRate.Denominator
            / plan.Output.FrameRate.Numerator;
        long availableMicroseconds = plan.Video.Clips.Sum(clip => clip.Mapping.Master.DurationMicroseconds);
        if (availableMicroseconds < requiredMicroseconds)
        {
            throw new PlanConstructionException(
                "planning.style_source_insufficient",
                "Available source material is shorter than the requested output duration.");
        }
    }

    private static StyleMotionPreset ToPreset(ReferenceMotionCategory motion) => motion switch
    {
        ReferenceMotionCategory.Pan => StyleMotionPreset.SubtlePan,
        ReferenceMotionCategory.Zoom => StyleMotionPreset.SubtleZoom,
        ReferenceMotionCategory.ZoomPan => StyleMotionPreset.SubtleZoomPan,
        _ => StyleMotionPreset.Static
    };

    private static ImmutableArray<StyleMotionKeyframe> CreateMotionKeyframes(
        OutputRange output,
        StyleMotionPreset preset)
    {
        if (output.DurationFrames == 1)
        {
            return preset switch
            {
                StyleMotionPreset.SubtlePan => [new(output.StartFrame, 1.04m, 0m, 0m, StyleMotionEasing.Linear)],
                StyleMotionPreset.SubtleZoom => [new(output.StartFrame, 1.05m, 0m, 0m, StyleMotionEasing.Linear)],
                StyleMotionPreset.SubtleZoomPan => [new(output.StartFrame, 1.05m, 0m, 0m, StyleMotionEasing.Linear)],
                _ => [new(output.StartFrame, 1m, 0m, 0m, StyleMotionEasing.Linear)]
            };
        }

        int lastFrame = output.EndFrame - 1;
        return preset switch
        {
            StyleMotionPreset.SubtlePan =>
            [
                new(output.StartFrame, 1.04m, -0.04m, 0m, StyleMotionEasing.EaseInOut),
                new(lastFrame, 1.04m, 0.04m, 0m, StyleMotionEasing.EaseInOut)
            ],
            StyleMotionPreset.SubtleZoom =>
            [
                new(output.StartFrame, 1m, 0m, 0m, StyleMotionEasing.EaseInOut),
                new(lastFrame, 1.1m, 0m, 0m, StyleMotionEasing.EaseInOut)
            ],
            StyleMotionPreset.SubtleZoomPan =>
            [
                new(output.StartFrame, 1.02m, -0.03m, 0m, StyleMotionEasing.EaseInOut),
                new(lastFrame, 1.1m, 0.03m, 0m, StyleMotionEasing.EaseInOut)
            ],
            _ => [new(output.StartFrame, 1m, 0m, 0m, StyleMotionEasing.Linear)]
        };
    }
}
