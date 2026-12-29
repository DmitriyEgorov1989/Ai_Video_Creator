using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Application.Editing;

/// <summary>Роль выбранного сегмента в объяснимой истории.</summary>
public enum StoryRole
{
    Hook,
    Context,
    Value,
    Conclusion
}

/// <summary>Сегмент, выбранный для структуры истории.</summary>
public sealed record StorySegment(SegmentId SegmentId, StoryRole Role, string Text);

/// <summary>Результат Semantic Story Director.</summary>
public sealed record SemanticStoryDecision(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons,
    ImmutableArray<StorySegment> Segments)
    : EditingDecision(SkillId, SkillVersion, Status, Reasons);

/// <summary>Кандидат на первый фрагмент без выдуманного текста.</summary>
public sealed record HookCandidate(SegmentId SegmentId, string Text, decimal Score);

/// <summary>Результат Hook Builder.</summary>
public sealed record HookDecision(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons,
    ImmutableArray<HookCandidate> Candidates)
    : EditingDecision(SkillId, SkillVersion, Status, Reasons);

/// <summary>Безопасное изменение границ разрешённого сегмента.</summary>
public sealed record SmartCutEdit(SegmentId SegmentId, SourceMapping Mapping, string Reason);

/// <summary>Результат Smart Cut.</summary>
public sealed record SmartCutDecision(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons,
    ImmutableArray<SmartCutEdit> Edits)
    : EditingDecision(SkillId, SkillVersion, Status, Reasons);

/// <summary>Оценка выбранного кадра или сегмента.</summary>
public sealed record BestShotSelection(
    SegmentId SegmentId,
    decimal Score,
    decimal SemanticRelevance,
    decimal Sharpness,
    decimal Composition,
    decimal Motion);

/// <summary>Результат Best Shot Selector.</summary>
public sealed record BestShotDecision(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons,
    ImmutableArray<BestShotSelection> Selections)
    : EditingDecision(SkillId, SkillVersion, Status, Reasons);

/// <summary>Ритмический интервал сегмента на выходной шкале.</summary>
public sealed record PacingShot(SegmentId SegmentId, OutputRange Output, bool Accent, bool RestPoint);

/// <summary>Результат Pacing Director.</summary>
public sealed record PacingDecision(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons,
    ImmutableArray<PacingShot> Shots,
    decimal CutDensity)
    : EditingDecision(SkillId, SkillVersion, Status, Reasons);

/// <summary>Выбирает структуру истории из существующих речевых сегментов.</summary>
public sealed class SemanticStorySkill : IEditingSkill
{
    /// <inheritdoc />
    public string Id => "semantic-story";

    /// <inheritdoc />
    public string Version => "1.0.0";

    /// <inheritdoc />
    public ImmutableArray<string> Prerequisites => [];

    /// <inheritdoc />
    public EditingDecision Evaluate(EditingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Analysis is null && context.MultiSourceAnalysis is null)
        {
            return new SemanticStoryDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("story.analysis_missing", "Analysis is required to build a story.")], []);
        }

        List<StorySegment> segments = context.AllowedSegments
            .Select((segment, index) =>
            {
                string text = string.Join(' ', context.WordsFor(segment.Mapping)
                    .Where(word => word.Interval.Intersects(segment.Mapping.Master))
                    .Select(word => word.Text));
                StoryRole role = index == 0
                    ? StoryRole.Hook
                    : index == context.AllowedSegments.Length - 1
                        ? StoryRole.Conclusion
                        : index % 2 == 0 ? StoryRole.Value : StoryRole.Context;
                return new StorySegment(segment.Id, role, text);
            })
            .Where(segment => context.Analysis?.SchemaVersion == 4 && context.MultiSourceAnalysis is null
                || !string.IsNullOrWhiteSpace(segment.Text))
            .ToList();

        return segments.Count == 0
            ? new SemanticStoryDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("story.speech_missing", "No allowed segment has linked speech.")], [])
            : new SemanticStoryDecision(Id, Version, EditingDecisionStatus.Applied,
                [context.Analysis?.SchemaVersion == 4 && context.MultiSourceAnalysis is null
                    ? new("story.source_continuity", "Chronological structure retains known source segments, including silent action.")
                    : new("story.known_segments_only", "Story structure uses only known segments and transcript text.")],
                segments.ToImmutableArray());
    }
}

/// <summary>Ранжирует реальные речевые hook-кандидаты.</summary>
public sealed class HookBuilderSkill : IEditingSkill
{
    /// <inheritdoc />
    public string Id => "hook-builder";

    /// <inheritdoc />
    public string Version => "1.0.0";

    /// <inheritdoc />
    public ImmutableArray<string> Prerequisites => ["semantic-story"];

    /// <inheritdoc />
    public EditingDecision Evaluate(EditingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Analysis is null && context.MultiSourceAnalysis is null)
        {
            return new HookDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("hook.analysis_missing", "Analysis is required to build hooks.")], []);
        }

        SemanticStoryDecision? story = context.PreviousDecisions?.GetValueOrDefault("semantic-story") as SemanticStoryDecision;
        if (story is null || story.Status != EditingDecisionStatus.Applied)
        {
            return new HookDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("hook.story_missing", "Semantic Story must be applied before Hook Builder.")], []);
        }

        Dictionary<SegmentId, SegmentAnalysisFeatures> features = context.SegmentFeatures
            .ToDictionary(item => item.SegmentId);
        StyleProfile? profile = context.StyleProfile;
        StyleCategory<VisualHookKind>? hook = profile?.Visual.Hook;
        bool useProfileHook = hook is not null
            && StyleProfileProjection.IsTrusted(hook, VisualHookKind.Unknown);
        VisualHookKind? appliedHook = useProfileHook ? hook!.Value : null;
        ImmutableArray<HookCandidate> candidates = story.Segments
            .Where(segment => !string.IsNullOrWhiteSpace(segment.Text))
            .Where(segment => useProfileHook
                || segment.Role == StoryRole.Hook
                || segment.Role == StoryRole.Context)
            .Select(segment => new HookCandidate(
                segment.SegmentId,
                segment.Text,
                features.TryGetValue(segment.SegmentId, out SegmentAnalysisFeatures? value)
                    ? value.SemanticRelevance + HookRoleBonus(appliedHook, segment.Role)
                    : 0.5m + HookRoleBonus(appliedHook, segment.Role)))
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.SegmentId.Value)
            .ToImmutableArray();

        ImmutableArray<EditingDecisionReason>.Builder reasons = ImmutableArray.CreateBuilder<EditingDecisionReason>();
        reasons.Add(new("hook.ranked_known_candidates", "Hooks are ranked from known transcript segments."));
        if (profile is not null && hook is not null)
        {
            reasons.Add(StyleProfileProjection.CategoryReason(
                profile,
                "hook.archetype",
                hook,
                useProfileHook));
        }

        return candidates.IsEmpty
            ? new HookDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("hook.candidates_missing", "No real speech hook candidate is available.")], [])
            : new HookDecision(Id, Version, EditingDecisionStatus.Applied,
                reasons.ToImmutable(), candidates);
    }

    private static decimal HookRoleBonus(VisualHookKind? hook, StoryRole role) => (hook, role) switch
    {
        (VisualHookKind.ResultFirst, StoryRole.Value or StoryRole.Conclusion) => 0.25m,
        (VisualHookKind.Demonstration, StoryRole.Context or StoryRole.Value) => 0.2m,
        (VisualHookKind.ProductReveal, StoryRole.Hook) => 0.2m,
        (VisualHookKind.TalkingHead, StoryRole.Hook or StoryRole.Context) => 0.15m,
        (VisualHookKind.TextLed, StoryRole.Hook) => 0.15m,
        _ => 0m
    };
}

/// <summary>Удаляет только безопасные повторяющиеся и pause-covered границы.</summary>
public sealed class SmartCutSkill : IEditingSkill
{
    /// <inheritdoc />
    public string Id => "smart-cut";

    /// <inheritdoc />
    public string Version => "1.0.0";

    /// <inheritdoc />
    public ImmutableArray<string> Prerequisites => ["semantic-story"];

    /// <inheritdoc />
    public EditingDecision Evaluate(EditingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Analysis is null && context.MultiSourceAnalysis is null)
        {
            return new SmartCutDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("cut.analysis_missing", "Analysis is required for Smart Cut.")], []);
        }

        if (context.Analysis?.SchemaVersion == 4 && context.MultiSourceAnalysis is null)
            return new SmartCutDecision(Id, Version, EditingDecisionStatus.Applied,
                [new("cut.source_continuity", "Analysis V4 already removed only measured static silence; retained source ranges must remain intact.")], []);

        ImmutableHashSet<string> duplicateGroups = context.SegmentFeatures
            .Where(feature => feature.DuplicateGroup is not null)
            .GroupBy(feature => feature.DuplicateGroup!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToImmutableHashSet(StringComparer.Ordinal);
        ImmutableArray<SmartCutEdit> edits = context.AllowedSegments
            .Select(segment => CreateEdit(segment, context, duplicateGroups))
            .Where(edit => edit is not null)
            .Select(edit => edit!)
            .ToImmutableArray();

        return new SmartCutDecision(Id, Version, EditingDecisionStatus.Applied,
            [new("cut.whole_words_only", "Smart Cut changes boundaries only at complete word intervals.")], edits);
    }

    private static SmartCutEdit? CreateEdit(
        AllowedSegment segment,
        EditingContext context,
        ImmutableHashSet<string> duplicateGroups)
    {
        WordTiming[] words = context.WordsFor(segment.Mapping)
            .Where(word => segment.Mapping.Master.Contains(word.Interval))
            .OrderBy(word => word.Interval.StartMicroseconds)
            .ToArray();
        if (words.Length == 0)
        {
            return null;
        }

        long start = segment.Mapping.Master.StartMicroseconds;
        long end = segment.Mapping.Master.EndMicroseconds;
        ImmutableArray<MasterRange> pauses = context.PausesFor(segment.Mapping.MasterAssetId);
        if (IsPauseCovered(start, words[0].Interval.StartMicroseconds, pauses))
        {
            start = words[0].Interval.StartMicroseconds;
        }

        if (IsPauseCovered(words[^1].Interval.EndMicroseconds, end, pauses))
        {
            end = words[^1].Interval.EndMicroseconds;
        }

        if (start == segment.Mapping.Master.StartMicroseconds && end == segment.Mapping.Master.EndMicroseconds)
        {
            return null;
        }

        SourceMapping mapping = segment.Mapping with
        {
            Master = new MasterRange(start, end),
            Original = new OriginalRange(
                segment.Mapping.Original.StartMicroseconds + start - segment.Mapping.Master.StartMicroseconds,
                segment.Mapping.Original.EndMicroseconds - segment.Mapping.Master.EndMicroseconds + end)
        };
        string reason = context.SegmentFeatures.Any(feature =>
            feature.SegmentId == segment.Id && feature.DuplicateGroup is not null
            && duplicateGroups.Contains(feature.DuplicateGroup))
            ? "duplicate-boundary"
            : "pause-boundary";
        return new(segment.Id, mapping, reason);
    }

    private static bool IsPauseCovered(long start, long end, ImmutableArray<MasterRange> pauses)
    {
        if (start >= end)
        {
            return true;
        }

        long cursor = start;
        foreach (MasterRange pause in pauses.OrderBy(pause => pause.StartMicroseconds))
        {
            if (pause.EndMicroseconds <= cursor)
            {
                continue;
            }

            if (pause.StartMicroseconds > cursor)
            {
                return false;
            }

            cursor = Math.Max(cursor, pause.EndMicroseconds);
            if (cursor >= end)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Выбирает сегменты по объяснимой комбинации качества.</summary>
public sealed class BestShotSelectorSkill : IEditingSkill
{
    /// <inheritdoc />
    public string Id => "best-shot";

    /// <inheritdoc />
    public string Version => "1.0.0";

    /// <inheritdoc />
    public ImmutableArray<string> Prerequisites => ["semantic-story"];

    /// <inheritdoc />
    public EditingDecision Evaluate(EditingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.SegmentFeatures.IsEmpty)
        {
            return new BestShotDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("shot.features_missing", "Visual quality features are required for Best Shot.")], []);
        }

        ImmutableArray<BestShotSelection> selections = context.SegmentFeatures
            .Select(feature => new BestShotSelection(
                feature.SegmentId,
                feature.SemanticRelevance * 0.4m
                    + feature.Sharpness * 0.25m
                    + feature.Composition * 0.2m
                    + feature.Motion * 0.15m,
                feature.SemanticRelevance,
                feature.Sharpness,
                feature.Composition,
                feature.Motion))
            .OrderByDescending(selection => selection.Score)
            .ThenBy(selection => selection.SegmentId.Value)
            .ToImmutableArray();
        return new BestShotDecision(Id, Version, EditingDecisionStatus.Applied,
            [new("shot.explainable_score", "Score weights semantic relevance, sharpness, composition and motion.")], selections);
    }
}

/// <summary>Распределяет выходную длительность по содержательным сегментам.</summary>
public sealed class PacingDirectorSkill : IEditingSkill
{
    /// <inheritdoc />
    public string Id => "pacing-director";

    /// <inheritdoc />
    public string Version => "1.0.0";

    /// <inheritdoc />
    public ImmutableArray<string> Prerequisites => ["semantic-story"];

    /// <inheritdoc />
    public EditingDecision Evaluate(EditingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        AnalysisResult? analysis = context.Analysis;
        if ((analysis is null && context.MultiSourceAnalysis is null) || context.AllowedSegments.IsEmpty)
        {
            return new PacingDecision(Id, Version, EditingDecisionStatus.Unavailable,
                [new("pacing.segments_missing", "Allowed segments are required for pacing.")], [], 0m);
        }

        SmartCutDecision? cut = context.PreviousDecisions?.GetValueOrDefault("smart-cut") as SmartCutDecision;
        IReadOnlyDictionary<SegmentId, SourceMapping>? effectiveMappings = cut?.Edits
            .ToDictionary(edit => edit.SegmentId, edit => edit.Mapping);
        // V3 накладывает нормализованный ритм после построения source timeline.
        // Legacy-длительности каждого фрагмента здесь потребовали бы растяжения или повторения исходника.
        bool chronological = analysis?.SchemaVersion == 4 && context.MultiSourceAnalysis is null;
        StyleProfile? profile = chronological || context.StyleProfile?.ReferenceAnalysis is not null
            ? null : context.StyleProfile;
        decimal? medianShotMilliseconds = profile is null
            ? null
            : StyleProfileProjection.TrustedValue(profile.Pacing.MedianShotDurationMilliseconds);
        decimal? cutsPerMinute = profile is null
            ? null
            : StyleProfileProjection.TrustedValue(profile.Pacing.CutsPerMinute);
        decimal? openingShotMilliseconds = profile is null
            ? null
            : StyleProfileProjection.TrustedValue(profile.Pacing.OpeningShotDurationMilliseconds);
        decimal? targetShotMilliseconds = ResolveTargetShotMilliseconds(
            medianShotMilliseconds,
            cutsPerMinute);
        int cursor = 0;
        long selectedDuration = chronological ? long.MaxValue : context.Settings.TargetDurationSeconds is int targetSeconds
            ? targetSeconds * 1_000_000L
            : analysis is null
                ? context.AllowedSegments.Sum(segment => segment.Mapping.Master.DurationMicroseconds)
                : new ReelsProfileCatalog().SelectSemanticDurationMicroseconds(analysis, effectiveMappings);
        long cumulativeDuration = 0;
        ImmutableArray<PacingShot>.Builder shots = ImmutableArray.CreateBuilder<PacingShot>();
        var sourceSegments = chronological
            ? context.AllowedSegments.Where(segment => segment.IsApproved).OrderBy(segment => segment.Mapping.Original.StartMicroseconds).ToImmutableArray()
            : context.AllowedSegments;
        for (int index = 0; index < sourceSegments.Length; index++)
        {
            AllowedSegment segment = sourceSegments[index];
            SourceMapping mapping = effectiveMappings?.GetValueOrDefault(segment.Id) ?? segment.Mapping;
            if (index > 0 && cumulativeDuration >= selectedDuration)
                break;
            long outputDurationMicroseconds = ResolveOutputDurationMicroseconds(
                mapping.Master.DurationMicroseconds,
                index == 0 ? openingShotMilliseconds ?? targetShotMilliseconds : targetShotMilliseconds);
            int duration = TimelineMath.ToNearestFrameCount(outputDurationMicroseconds, new FrameRate(30, 1));
            if (chronological)
                duration = Math.Max(1, checked((int)((cumulativeDuration + mapping.Master.DurationMicroseconds) * 30L / 1_000_000L)) - cursor);
            OutputRange output = new(cursor, cursor + duration);
            shots.Add(new(segment.Id, output,
                index == 0 || context.Settings.Tempo == EditTempo.Dynamic && index % 2 == 1,
                context.Settings.Tempo == EditTempo.Calm && index % 2 == 0));
            cursor += duration;
            cumulativeDuration += mapping.Master.DurationMicroseconds;
        }

        decimal density = cursor == 0 ? 0m : (context.AllowedSegments.Length - 1) / (decimal)cursor;
        ImmutableArray<EditingDecisionReason>.Builder reasons = ImmutableArray.CreateBuilder<EditingDecisionReason>();
        reasons.Add(new("pacing.contiguous_timeline", "Pacing creates a contiguous output timeline in frames."));
        if (profile is not null)
        {
            reasons.Add(StyleProfileProjection.MetricReason(
                profile,
                "pacing.median-shot-duration",
                profile.Pacing.MedianShotDurationMilliseconds,
                medianShotMilliseconds is not null));
            reasons.Add(StyleProfileProjection.MetricReason(
                profile,
                "pacing.cuts-per-minute",
                profile.Pacing.CutsPerMinute,
                cutsPerMinute is > 0m));
            reasons.Add(StyleProfileProjection.MetricReason(
                profile,
                "pacing.opening-shot-duration",
                profile.Pacing.OpeningShotDurationMilliseconds,
                openingShotMilliseconds is not null));
        }
        return new PacingDecision(Id, Version, EditingDecisionStatus.Applied,
            reasons.ToImmutable(), shots.ToImmutable(), density);
    }

    private static decimal? ResolveTargetShotMilliseconds(
        decimal? medianShotMilliseconds,
        decimal? cutsPerMinute)
    {
        decimal? cutIntervalMilliseconds = cutsPerMinute is > 0m
            ? 60_000m / cutsPerMinute.Value
            : null;
        return (medianShotMilliseconds, cutIntervalMilliseconds) switch
        {
            (decimal median, decimal cutInterval) => (median + cutInterval) / 2m,
            (decimal median, null) => median,
            (null, decimal cutInterval) => cutInterval,
            _ => null
        };
    }

    private static long ResolveOutputDurationMicroseconds(
        long sourceDurationMicroseconds,
        decimal? targetMilliseconds)
    {
        if (targetMilliseconds is null)
        {
            return sourceDurationMicroseconds;
        }

        decimal safeMilliseconds = Math.Clamp(targetMilliseconds.Value, 250m, 10_000m);
        return checked((long)Math.Round(
            safeMilliseconds * 1_000m,
            MidpointRounding.AwayFromZero));
    }
}

file static class MasterRangeExtensions
{
    public static bool Intersects(this MasterRange left, MasterRange right) =>
        left.StartMicroseconds < right.EndMicroseconds && right.StartMicroseconds < left.EndMicroseconds;
}
