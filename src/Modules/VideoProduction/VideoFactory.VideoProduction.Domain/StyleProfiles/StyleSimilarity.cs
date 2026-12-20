namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>Определяет состояние отдельной метрики сходства стиля.</summary>
public enum StyleSimilarityMetricStatus
{
    /// <summary>Метрика рассчитана по доступным данным.</summary>
    Measured,
    /// <summary>Метрика пропущена с явной причиной и не добавляет баллы.</summary>
    Skipped
}

/// <summary>Определяет проверенную причину пропуска метрики сходства.</summary>
public enum StyleSimilaritySkipReason
{
    /// <summary>Необходимое измерение отсутствует в эталоне.</summary>
    ReferenceMetricUnavailable,
    /// <summary>Необходимое измерение отсутствует в результате.</summary>
    RenderedMetricUnavailable,
    /// <summary>Данных недостаточно для корректного сопоставления.</summary>
    InsufficientComparableData,
    /// <summary>Анализатор не измеряет вид, длительность и направление перехода.</summary>
    TransitionEffectsUnavailable
}

/// <summary>Содержит результат сравнения границ сцен.</summary>
/// <param name="Status">Состояние метрики.</param>
/// <param name="ScoreFraction">Баллы от <c>0</c> до <c>1</c>; для пропущенной метрики равны <c>0</c>.</param>
/// <param name="NormalizedMeanAbsoluteError">Средняя абсолютная ошибка на шкале <c>0..1</c> или <see langword="null" />.</param>
/// <param name="MeanAbsoluteErrorSeconds">Диагностическая ошибка в секундах исходных длительностей или <see langword="null" />.</param>
/// <param name="ComparedBoundaryCount">Число сопоставленных границ.</param>
/// <param name="UnmatchedShotCount">Число несопоставленных сцен.</param>
/// <param name="SkipReason">Причина пропуска или <see langword="null" /> для измеренной метрики.</param>
public sealed record StyleSimilarityCutTiming(
    StyleSimilarityMetricStatus Status,
    decimal ScoreFraction,
    decimal? NormalizedMeanAbsoluteError,
    decimal? MeanAbsoluteErrorSeconds,
    int ComparedBoundaryCount,
    int UnmatchedShotCount,
    StyleSimilaritySkipReason? SkipReason);

/// <summary>Содержит результат сравнения нормализованных длительностей сцен.</summary>
/// <param name="Status">Состояние метрики.</param>
/// <param name="ScoreFraction">Баллы от <c>0</c> до <c>1</c>.</param>
/// <param name="MeanRelativeError">Средняя относительная ошибка или <see langword="null" />.</param>
/// <param name="ComparedShotCount">Число сопоставленных сцен.</param>
/// <param name="UnmatchedShotCount">Число несопоставленных сцен.</param>
/// <param name="SkipReason">Причина пропуска или <see langword="null" />.</param>
public sealed record StyleSimilarityShotDuration(
    StyleSimilarityMetricStatus Status,
    decimal ScoreFraction,
    decimal? MeanRelativeError,
    int ComparedShotCount,
    int UnmatchedShotCount,
    StyleSimilaritySkipReason? SkipReason);

/// <summary>Содержит долю совпадений дискретного признака сопоставленных сцен.</summary>
/// <param name="Status">Состояние метрики.</param>
/// <param name="ScoreFraction">Баллы от <c>0</c> до <c>1</c>.</param>
/// <param name="MatchFraction">Доля совпадений или <see langword="null" />.</param>
/// <param name="MatchedCount">Число совпадений.</param>
/// <param name="ComparedCount">Число сравнений.</param>
/// <param name="SkipReason">Причина пропуска или <see langword="null" />.</param>
public sealed record StyleSimilarityMatchMetric(
    StyleSimilarityMetricStatus Status,
    decimal ScoreFraction,
    decimal? MatchFraction,
    int MatchedCount,
    int ComparedCount,
    StyleSimilaritySkipReason? SkipReason);

/// <summary>Содержит результат опционального сравнения геометрии captions.</summary>
/// <param name="Status">Состояние метрики.</param>
/// <param name="ScoreFraction">Баллы от <c>0</c> до <c>1</c>.</param>
/// <param name="MeanBoundingBoxIntersectionOverUnion">Средний IoU или <see langword="null" />.</param>
/// <param name="ComparedCaptionCount">Число сравнений.</param>
/// <param name="SkipReason">Причина пропуска или <see langword="null" />.</param>
public sealed record StyleSimilarityCaptionMetric(
    StyleSimilarityMetricStatus Status,
    decimal ScoreFraction,
    decimal? MeanBoundingBoxIntersectionOverUnion,
    int ComparedCaptionCount,
    StyleSimilaritySkipReason? SkipReason);

/// <summary>Содержит результат сравнения темпа музыки.</summary>
/// <param name="Status">Состояние метрики.</param>
/// <param name="ScoreFraction">Баллы от <c>0</c> до <c>1</c>.</param>
/// <param name="AbsoluteError">Абсолютная ошибка в ударах в минуту или <see langword="null" />.</param>
/// <param name="SkipReason">Причина пропуска или <see langword="null" />.</param>
public sealed record StyleSimilarityBpmMetric(
    StyleSimilarityMetricStatus Status,
    decimal ScoreFraction,
    decimal? AbsoluteError,
    StyleSimilaritySkipReason? SkipReason);

/// <summary>Представляет детерминированный результат Style Similarity V2.</summary>
/// <param name="Score">Итог от <c>0</c> до <c>100</c> только по измеренным метрикам; полнота учитывается отдельно.</param>
/// <param name="CoverageFraction">Доля измеренных метрик.</param>
/// <param name="CutTiming">Сравнение границ сцен.</param>
/// <param name="ShotDuration">Сравнение длительностей сцен.</param>
/// <param name="HardCutBoundaries">Доля сопоставленных границ сцен без оценки эффектов перехода.</param>
/// <param name="Motion">Сравнение грубых категорий движения.</param>
/// <param name="Captions">Сравнение caption bbox.</param>
/// <param name="BeatsPerMinute">Сравнение BPM.</param>
public sealed record StyleSimilarityResult(
    decimal Score,
    decimal CoverageFraction,
    StyleSimilarityCutTiming CutTiming,
    StyleSimilarityShotDuration ShotDuration,
    StyleSimilarityMatchMetric HardCutBoundaries,
    StyleSimilarityMatchMetric Motion,
    StyleSimilarityCaptionMetric Captions,
    StyleSimilarityBpmMetric BeatsPerMinute)
{
    /// <summary>Вид, длительность и направление переходов не измеряются текущим анализатором.</summary>
    public StyleSimilarityMatchMetric Transitions => new(StyleSimilarityMetricStatus.Skipped,
        0m, null, 0, 0, StyleSimilaritySkipReason.TransitionEffectsUnavailable);

    /// <summary>Данных достаточно только при измеренных границах, длительностях и движении; BPM и OCR необязательны.</summary>
    public bool HasSufficientCoverage => CutTiming.Status == StyleSimilarityMetricStatus.Measured
        && ShotDuration.Status == StyleSimilarityMetricStatus.Measured
        && HardCutBoundaries.Status == StyleSimilarityMetricStatus.Measured
        && Motion.Status == StyleSimilarityMetricStatus.Measured;
}

/// <summary>Детерминированно сравнивает owned-измерения эталона и результата.</summary>
public static class StyleSimilarityCalculator
{
    private const int MetricCount = 7;

    /// <summary>Рассчитывает Style Similarity V2 без обращения к внешним системам.</summary>
    /// <param name="reference">Измерения эталона; <see langword="null" /> недопустимы.</param>
    /// <param name="rendered">Измерения результата; <see langword="null" /> недопустимы.</param>
    /// <returns>Нормализованные метрики и итоговый балл.</returns>
    public static StyleSimilarityResult Calculate(
        ReferenceStyleAnalysis reference,
        ReferenceStyleAnalysis rendered)
    {
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(rendered);

        IReadOnlyList<ShotMatch> matches = MatchShots(reference, rendered);
        int unmatchedShots = reference.Shots.Length + rendered.Shots.Length - 2 * matches.Count;
        int comparedBoundaries = Math.Max(0, matches.Count - 1);

        StyleSimilarityCutTiming cutTiming = CalculateCutTiming(
            reference,
            rendered,
            matches,
            comparedBoundaries,
            unmatchedShots);
        StyleSimilarityShotDuration shotDuration = CalculateShotDuration(
            reference,
            rendered,
            matches,
            unmatchedShots);
        StyleSimilarityMatchMetric transitions = CalculateTransitions(
            reference.Shots.Length,
            rendered.Shots.Length,
            comparedBoundaries);
        StyleSimilarityMatchMetric motion = CalculateMotion(reference, rendered, matches);
        StyleSimilarityCaptionMetric captions = new(
            StyleSimilarityMetricStatus.Skipped,
            0m,
            null,
            0,
            StyleSimilaritySkipReason.ReferenceMetricUnavailable);
        StyleSimilarityBpmMetric bpm = CalculateBpm(reference, rendered);

        decimal[] scores =
        [
            cutTiming.ScoreFraction,
            shotDuration.ScoreFraction,
            transitions.ScoreFraction,
            motion.ScoreFraction,
            captions.ScoreFraction,
            bpm.ScoreFraction
        ];
        int measuredCount =
            (cutTiming.Status == StyleSimilarityMetricStatus.Measured ? 1 : 0)
            + (shotDuration.Status == StyleSimilarityMetricStatus.Measured ? 1 : 0)
            + (transitions.Status == StyleSimilarityMetricStatus.Measured ? 1 : 0)
            + (motion.Status == StyleSimilarityMetricStatus.Measured ? 1 : 0)
            + (captions.Status == StyleSimilarityMetricStatus.Measured ? 1 : 0)
            + (bpm.Status == StyleSimilarityMetricStatus.Measured ? 1 : 0);

        return new StyleSimilarityResult(
            measuredCount == 0 ? 0m : Round(scores.Sum() / measuredCount * 100m),
            Round(measuredCount / (decimal)MetricCount),
            cutTiming,
            shotDuration,
            transitions,
            motion,
            captions,
            bpm);
    }

    private static StyleSimilarityCutTiming CalculateCutTiming(
        ReferenceStyleAnalysis reference,
        ReferenceStyleAnalysis rendered,
        IReadOnlyList<ShotMatch> matches,
        int comparedBoundaries,
        int unmatchedShots)
    {
        if (comparedBoundaries == 0)
        {
            return new(
                StyleSimilarityMetricStatus.Skipped,
                0m,
                null,
                null,
                0,
                unmatchedShots,
                StyleSimilaritySkipReason.InsufficientComparableData);
        }

        decimal normalizedError = 0m;
        decimal secondsError = 0m;
        for (int index = 0; index < comparedBoundaries; index++)
        {
            decimal referenceBoundary = reference.Shots[matches[index + 1].ReferenceIndex].StartFraction;
            decimal renderedBoundary = rendered.Shots[matches[index + 1].RenderedIndex].StartFraction;
            normalizedError += Math.Abs(referenceBoundary - renderedBoundary);
            secondsError += Math.Abs(
                referenceBoundary * reference.Metadata.DurationMilliseconds / 1000m
                - renderedBoundary * rendered.Metadata.DurationMilliseconds / 1000m);
        }

        decimal normalizedMae = normalizedError / comparedBoundaries;
        decimal unmatchedPenalty = unmatchedShots / (decimal)Math.Max(reference.Shots.Length, rendered.Shots.Length);
        return new(
            StyleSimilarityMetricStatus.Measured,
            Round(1m - Math.Min(1m, normalizedMae + unmatchedPenalty)),
            Round(normalizedMae),
            Round(secondsError / comparedBoundaries),
            comparedBoundaries,
            unmatchedShots,
            null);
    }

    private static StyleSimilarityShotDuration CalculateShotDuration(
        ReferenceStyleAnalysis reference,
        ReferenceStyleAnalysis rendered,
        IReadOnlyList<ShotMatch> matches,
        int unmatchedShots)
    {
        decimal relativeError = 0m;
        foreach (ShotMatch match in matches)
        {
            ReferenceStyleShot referenceShot = reference.Shots[match.ReferenceIndex];
            ReferenceStyleShot renderedShot = rendered.Shots[match.RenderedIndex];
            decimal referenceDuration = referenceShot.EndFraction - referenceShot.StartFraction;
            decimal renderedDuration = renderedShot.EndFraction - renderedShot.StartFraction;
            relativeError += Math.Abs(renderedDuration - referenceDuration) / referenceDuration;
        }

        decimal meanRelativeError = relativeError / matches.Count;
        decimal unmatchedPenalty = unmatchedShots / (decimal)Math.Max(reference.Shots.Length, rendered.Shots.Length);
        return new(
            StyleSimilarityMetricStatus.Measured,
            Round(1m - Math.Min(1m, meanRelativeError + unmatchedPenalty)),
            Round(meanRelativeError),
            matches.Count,
            unmatchedShots,
            null);
    }

    private static StyleSimilarityMatchMetric CalculateTransitions(
        int referenceShotCount,
        int renderedShotCount,
        int comparedBoundaries)
    {
        int maximumBoundaryCount = Math.Max(referenceShotCount - 1, renderedShotCount - 1);
        if (maximumBoundaryCount == 0)
        {
            return new(
                StyleSimilarityMetricStatus.Skipped,
                0m,
                null,
                0,
                0,
                StyleSimilaritySkipReason.InsufficientComparableData);
        }

        decimal fraction = comparedBoundaries / (decimal)maximumBoundaryCount;
        return new(
            StyleSimilarityMetricStatus.Measured,
            Round(fraction),
            Round(fraction),
            comparedBoundaries,
            maximumBoundaryCount,
            null);
    }

    private static StyleSimilarityMatchMetric CalculateMotion(
        ReferenceStyleAnalysis reference,
        ReferenceStyleAnalysis rendered,
        IReadOnlyList<ShotMatch> matches)
    {
        int comparable = 0;
        int matched = 0;
        foreach (ShotMatch match in matches)
        {
            ReferenceMotionCategory referenceMotion = reference.Shots[match.ReferenceIndex].Motion;
            ReferenceMotionCategory renderedMotion = rendered.Shots[match.RenderedIndex].Motion;
            if (referenceMotion == ReferenceMotionCategory.Unknown
                || renderedMotion == ReferenceMotionCategory.Unknown)
                continue;
            comparable++;
            if (referenceMotion == renderedMotion) matched++;
        }

        if (comparable == 0)
        {
            return new(
                StyleSimilarityMetricStatus.Skipped,
                0m,
                null,
                0,
                0,
                StyleSimilaritySkipReason.InsufficientComparableData);
        }

        decimal fraction = matched / (decimal)comparable;
        return new(
            StyleSimilarityMetricStatus.Measured,
            Round(fraction),
            Round(fraction),
            matched,
            comparable,
            null);
    }

    private static IReadOnlyList<ShotMatch> MatchShots(
        ReferenceStyleAnalysis reference,
        ReferenceStyleAnalysis rendered)
    {
        int referenceCount = reference.Shots.Length;
        int renderedCount = rendered.Shots.Length;
        decimal[,] scores = new decimal[referenceCount + 1, renderedCount + 1];
        AlignmentStep[,] steps = new AlignmentStep[referenceCount + 1, renderedCount + 1];
        for (int referenceIndex = 1; referenceIndex <= referenceCount; referenceIndex++)
        {
            for (int renderedIndex = 1; renderedIndex <= renderedCount; renderedIndex++)
            {
                ReferenceStyleShot referenceShot = reference.Shots[referenceIndex - 1];
                ReferenceStyleShot renderedShot = rendered.Shots[renderedIndex - 1];
                decimal overlap = Math.Max(
                    0m,
                    Math.Min(referenceShot.EndFraction, renderedShot.EndFraction)
                    - Math.Max(referenceShot.StartFraction, renderedShot.StartFraction));
                decimal matchScore = scores[referenceIndex - 1, renderedIndex - 1] + overlap;
                decimal skipReferenceScore = scores[referenceIndex - 1, renderedIndex];
                decimal skipRenderedScore = scores[referenceIndex, renderedIndex - 1];
                if (overlap > 0m && matchScore >= skipReferenceScore && matchScore >= skipRenderedScore)
                {
                    scores[referenceIndex, renderedIndex] = matchScore;
                    steps[referenceIndex, renderedIndex] = AlignmentStep.Match;
                }
                else if (skipReferenceScore >= skipRenderedScore)
                {
                    scores[referenceIndex, renderedIndex] = skipReferenceScore;
                    steps[referenceIndex, renderedIndex] = AlignmentStep.SkipReference;
                }
                else
                {
                    scores[referenceIndex, renderedIndex] = skipRenderedScore;
                    steps[referenceIndex, renderedIndex] = AlignmentStep.SkipRendered;
                }
            }
        }

        List<ShotMatch> matches = [];
        int referenceCursor = referenceCount;
        int renderedCursor = renderedCount;
        while (referenceCursor > 0 && renderedCursor > 0)
        {
            switch (steps[referenceCursor, renderedCursor])
            {
                case AlignmentStep.Match:
                    matches.Add(new ShotMatch(referenceCursor - 1, renderedCursor - 1));
                    referenceCursor--;
                    renderedCursor--;
                    break;
                case AlignmentStep.SkipReference:
                    referenceCursor--;
                    break;
                default:
                    renderedCursor--;
                    break;
            }
        }
        matches.Reverse();
        return matches;
    }

    private static StyleSimilarityBpmMetric CalculateBpm(
        ReferenceStyleAnalysis reference,
        ReferenceStyleAnalysis rendered)
    {
        if (reference.BeatsPerMinute.Value is not decimal referenceBpm)
        {
            return new(StyleSimilarityMetricStatus.Skipped, 0m, null, StyleSimilaritySkipReason.ReferenceMetricUnavailable);
        }
        if (rendered.BeatsPerMinute.Value is not decimal renderedBpm)
        {
            return new(StyleSimilarityMetricStatus.Skipped, 0m, null, StyleSimilaritySkipReason.RenderedMetricUnavailable);
        }

        decimal error = Math.Abs(referenceBpm - renderedBpm);
        return new(
            StyleSimilarityMetricStatus.Measured,
            Round(1m - Math.Min(1m, error / referenceBpm)),
            Round(error),
            null);
    }

    private static decimal Round(decimal value) => Math.Round(value, 12, MidpointRounding.AwayFromZero);

    private readonly record struct ShotMatch(int ReferenceIndex, int RenderedIndex);

    private enum AlignmentStep
    {
        Match,
        SkipReference,
        SkipRendered
    }
}
