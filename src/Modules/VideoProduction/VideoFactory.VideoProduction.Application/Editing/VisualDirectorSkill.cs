using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Application.Editing;

/// <summary>Закрытый набор визуальных эффектов, выбираемых Visual Director.</summary>
public enum VisualEffectKind
{
    /// <summary>Плавное увеличение внутри одного shot.</summary>
    DynamicZoom,

    /// <summary>Выделение текста, уже выбранного Caption Director.</summary>
    TextHighlight,

    /// <summary>Короткий визуальный переход на границе shots.</summary>
    VisualTransition
}

/// <summary>Визуальный эффект с явным происхождением и выходным интервалом.</summary>
/// <param name="Id">Стабильный уникальный идентификатор эффекта.</param>
/// <param name="Kind">Тип разрешённого эффекта.</param>
/// <param name="Output">Интервал эффекта на выходной шкале.</param>
/// <param name="Strength">Нормализованная интенсивность от 0 до 1.</param>
/// <param name="SourceSkillId">Идентификатор skill, создавшего эффект.</param>
public sealed record VisualEffectInstruction(
    string Id,
    VisualEffectKind Kind,
    OutputRange Output,
    decimal Strength,
    string SourceSkillId);

/// <summary>Результат Visual Director.</summary>
/// <param name="SkillId">Стабильный идентификатор skill.</param>
/// <param name="SkillVersion">Версия алгоритма.</param>
/// <param name="Status">Статус решения.</param>
/// <param name="Reasons">Детерминированные причины решения.</param>
/// <param name="Effects">Закрытые визуальные эффекты; может быть пустым.</param>
public sealed record VisualDirectorDecision(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons,
    ImmutableArray<VisualEffectInstruction> Effects)
    : EditingDecision(SkillId, SkillVersion, Status, Reasons);

/// <summary>Выбирает ограниченные эффекты только из утверждённых editing decisions.</summary>
public sealed class VisualDirectorSkill : IEditingSkill
{
    /// <inheritdoc />
    public string Id => "visual-director";

    /// <inheritdoc />
    public string Version => "1.0.0";

    /// <inheritdoc />
    public ImmutableArray<string> Prerequisites => ["pacing-director"];

    /// <inheritdoc />
    public EditingDecision Evaluate(EditingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        PacingDecision? pacing = context.PreviousDecisions?.GetValueOrDefault("pacing-director") as PacingDecision;
        CaptionDirectorDecision? captions = context.PreviousDecisions?.GetValueOrDefault("caption-director") as CaptionDirectorDecision;
        if (pacing?.Status != EditingDecisionStatus.Applied)
        {
            return new VisualDirectorDecision(
                Id,
                Version,
                EditingDecisionStatus.Unavailable,
                [new("visual.directing_missing", "An applied pacing decision is required.")],
                []);
        }

        StyleProfile? profile = context.StyleProfile;
        StyleCategory<MotionLevel>? motion = profile?.Visual.Motion;
        StyleCategory<PaletteStyle>? palette = profile?.Visual.Palette;
        StyleCategory<TransitionKind>? transition = profile?.Transitions.DominantKind;
        bool useMotion = motion is not null
            && StyleProfileProjection.IsTrusted(motion, MotionLevel.Unknown);
        bool usePalette = palette is not null
            && StyleProfileProjection.IsTrusted(palette, PaletteStyle.Unknown);
        bool useTransition = transition is not null
            && StyleProfileProjection.IsTrusted(transition, TransitionKind.Unknown);
        decimal zoomStrength = useMotion
            ? motion!.Value switch
            {
                MotionLevel.Low => 0.04m,
                MotionLevel.Medium => 0.1m,
                MotionLevel.High => 0.2m,
                _ => context.Style?.ZoomStrength ?? 0.12m
            }
            : context.Style?.ZoomStrength ?? 0.12m;

        ImmutableArray<VisualEffectInstruction>.Builder effects = ImmutableArray.CreateBuilder<VisualEffectInstruction>();
        int zoomIndex = 0;
        foreach (PacingShot shot in pacing.Shots.Where(shot => shot.Accent))
        {
            effects.Add(new(
                $"{Id}-zoom-{zoomIndex++}",
                VisualEffectKind.DynamicZoom,
                shot.Output,
                Math.Clamp(zoomStrength, 0m, 0.25m),
                Id));
        }

        int highlightIndex = 0;
        foreach (CaptionGroup group in captions?.Groups.Where(group => group.Highlight == CaptionHighlightMode.ActiveWord) ?? [])
        {
            effects.Add(new(
                $"{Id}-highlight-{highlightIndex++}",
                VisualEffectKind.TextHighlight,
                group.Output,
                1m,
                Id));
        }

        decimal transitionStrength = useTransition
            ? transition!.Value switch
            {
                TransitionKind.Dissolve => 0.2m,
                TransitionKind.Fade => 0.15m,
                TransitionKind.Wipe => 0.25m,
                _ => 0m
            }
            : context.Style?.TransitionStrength ?? 0.2m;
        int previousTransitionEnd = -1;
        for (int index = 1; index < pacing.Shots.Length && transitionStrength > 0m; index++)
        {
            int boundary = pacing.Shots[index].Output.StartFrame;
            int start = Math.Max(previousTransitionEnd, boundary - 1);
            int end = Math.Min(pacing.Shots[index].Output.EndFrame, boundary + 1);
            if (end <= start)
                continue;
            effects.Add(new(
                $"{Id}-transition-{index - 1}",
                VisualEffectKind.VisualTransition,
                new OutputRange(start, end),
                Math.Clamp(transitionStrength, 0m, 0.3m),
                Id));
            previousTransitionEnd = end;
        }

        ImmutableArray<EditingDecisionReason>.Builder reasons = ImmutableArray.CreateBuilder<EditingDecisionReason>();
        reasons.Add(new("visual.closed_effects", "Effects are derived from applied pacing and caption decisions."));
        if (profile is not null && motion is not null && palette is not null && transition is not null)
        {
            reasons.Add(StyleProfileProjection.CategoryReason(profile, "visual.motion", motion, useMotion));
            reasons.Add(StyleProfileProjection.CategoryReason(profile, "visual.palette", palette, usePalette));
            reasons.Add(StyleProfileProjection.CategoryReason(profile, "visual.transition", transition, useTransition));
        }

        return new VisualDirectorDecision(
            Id,
            Version,
            EditingDecisionStatus.Applied,
            reasons.ToImmutable(),
            effects.ToImmutable());
    }
}
