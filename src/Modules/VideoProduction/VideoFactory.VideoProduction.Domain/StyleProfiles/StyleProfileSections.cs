namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>
/// Описывает измеренный ритм эталонного монтажа.
/// </summary>
public sealed record PacingStyleProfile
{
    /// <summary>Получает длительность эталона в миллисекундах.</summary>
    public StyleMetric DurationMilliseconds { get; }

    /// <summary>Получает число монтажных планов.</summary>
    public StyleMetric ShotCount { get; }

    /// <summary>Получает число склеек в минуту.</summary>
    public StyleMetric CutsPerMinute { get; }

    /// <summary>Получает медианную длительность плана в миллисекундах.</summary>
    public StyleMetric MedianShotDurationMilliseconds { get; }

    /// <summary>Получает 25-й процентиль длительности плана в миллисекундах.</summary>
    public StyleMetric ShotDurationP25Milliseconds { get; }

    /// <summary>Получает 75-й процентиль длительности плана в миллисекундах.</summary>
    public StyleMetric ShotDurationP75Milliseconds { get; }

    /// <summary>Получает длительность первого плана в миллисекундах.</summary>
    public StyleMetric OpeningShotDurationMilliseconds { get; }

    /// <summary>
    /// Создаёт проверенную секцию ритма.
    /// </summary>
    /// <param name="durationMilliseconds">Наблюдение длительности эталона в миллисекундах; <see langword="null" /> недопустим.</param>
    /// <param name="shotCount">Наблюдение числа монтажных планов; <see langword="null" /> недопустим.</param>
    /// <param name="cutsPerMinute">Наблюдение числа склеек в минуту; <see langword="null" /> недопустим.</param>
    /// <param name="medianShotDurationMilliseconds">Наблюдение медианной длительности плана в миллисекундах; <see langword="null" /> недопустим.</param>
    /// <param name="shotDurationP25Milliseconds">Наблюдение 25-го процентиля длительности плана в миллисекундах; <see langword="null" /> недопустим.</param>
    /// <param name="shotDurationP75Milliseconds">Наблюдение 75-го процентиля длительности плана в миллисекундах; <see langword="null" /> недопустим.</param>
    /// <param name="openingShotDurationMilliseconds">Наблюдение длительности первого плана в миллисекундах; <see langword="null" /> недопустим.</param>
    public PacingStyleProfile(
        StyleMetric durationMilliseconds,
        StyleMetric shotCount,
        StyleMetric cutsPerMinute,
        StyleMetric medianShotDurationMilliseconds,
        StyleMetric shotDurationP25Milliseconds,
        StyleMetric shotDurationP75Milliseconds,
        StyleMetric openingShotDurationMilliseconds)
    {
        ValidateNonNegative(durationMilliseconds, nameof(durationMilliseconds));
        ValidateNonNegative(shotCount, nameof(shotCount));
        ValidateNonNegative(cutsPerMinute, nameof(cutsPerMinute));
        ValidateNonNegative(medianShotDurationMilliseconds, nameof(medianShotDurationMilliseconds));
        ValidateNonNegative(shotDurationP25Milliseconds, nameof(shotDurationP25Milliseconds));
        ValidateNonNegative(shotDurationP75Milliseconds, nameof(shotDurationP75Milliseconds));
        ValidateNonNegative(openingShotDurationMilliseconds, nameof(openingShotDurationMilliseconds));

        if (shotCount.Value is decimal count && decimal.Truncate(count) != count)
            throw new ArgumentOutOfRangeException(nameof(shotCount), "Shot count must be an integer.");
        if (shotDurationP25Milliseconds.Value is decimal p25
            && shotDurationP75Milliseconds.Value is decimal p75
            && p25 > p75)
            throw new ArgumentException("The 25th percentile cannot exceed the 75th percentile.");
        if (shotDurationP25Milliseconds.Value is decimal lowerQuartile
            && medianShotDurationMilliseconds.Value is decimal medianBelow
            && lowerQuartile > medianBelow)
            throw new ArgumentException("The median cannot be below the 25th percentile.");
        if (medianShotDurationMilliseconds.Value is decimal medianAbove
            && shotDurationP75Milliseconds.Value is decimal upperQuartile
            && medianAbove > upperQuartile)
            throw new ArgumentException("The median cannot exceed the 75th percentile.");

        DurationMilliseconds = durationMilliseconds;
        ShotCount = shotCount;
        CutsPerMinute = cutsPerMinute;
        MedianShotDurationMilliseconds = medianShotDurationMilliseconds;
        ShotDurationP25Milliseconds = shotDurationP25Milliseconds;
        ShotDurationP75Milliseconds = shotDurationP75Milliseconds;
        OpeningShotDurationMilliseconds = openingShotDurationMilliseconds;
    }

    private static void ValidateNonNegative(StyleMetric metric, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(metric, parameterName);
        if (metric.Value < 0m) throw new ArgumentOutOfRangeException(parameterName);
    }
}

/// <summary>
/// Описывает измеренные речевые характеристики эталонного монтажа.
/// </summary>
public sealed record SpeechStyleProfile
{
    /// <summary>Получает долю времени с речью от <c>0</c> до <c>1</c>.</summary>
    public StyleMetric SpeechRatioFraction { get; }

    /// <summary>Получает медианную длительность паузы в миллисекундах.</summary>
    public StyleMetric MedianPauseDurationMilliseconds { get; }

    /// <summary>Получает темп речи в словах в минуту.</summary>
    public StyleMetric WordsPerMinute { get; }

    /// <summary>Создаёт проверенную секцию речевых характеристик.</summary>
    /// <param name="speechRatioFraction">Наблюдение доли времени с речью от <c>0</c> до <c>1</c>; <see langword="null" /> недопустим.</param>
    /// <param name="medianPauseDurationMilliseconds">Наблюдение медианной длительности паузы в миллисекундах; <see langword="null" /> недопустим.</param>
    /// <param name="wordsPerMinute">Наблюдение темпа речи в словах в минуту; <see langword="null" /> недопустим.</param>
    public SpeechStyleProfile(
        StyleMetric speechRatioFraction,
        StyleMetric medianPauseDurationMilliseconds,
        StyleMetric wordsPerMinute)
    {
        ValidateRange(speechRatioFraction, 0m, 1m, nameof(speechRatioFraction));
        ValidateRange(medianPauseDurationMilliseconds, 0m, decimal.MaxValue, nameof(medianPauseDurationMilliseconds));
        ValidateRange(wordsPerMinute, 0m, decimal.MaxValue, nameof(wordsPerMinute));

        SpeechRatioFraction = speechRatioFraction;
        MedianPauseDurationMilliseconds = medianPauseDurationMilliseconds;
        WordsPerMinute = wordsPerMinute;
    }

    private static void ValidateRange(StyleMetric metric, decimal minimum, decimal maximum, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(metric, parameterName);
        if (metric.Value is decimal value && (value < minimum || value > maximum))
            throw new ArgumentOutOfRangeException(parameterName);
    }
}

/// <summary>Описывает подтверждённые визуальные характеристики эталонного монтажа.</summary>
/// <param name="Motion">Признак интенсивности движения; <see langword="null" /> недопустим.</param>
/// <param name="Exposure">Признак характера экспозиции; <see langword="null" /> недопустим.</param>
/// <param name="Palette">Признак характера палитры; <see langword="null" /> недопустим.</param>
/// <param name="Hook">Архетип первого визуального hook; <see langword="null" /> недопустим.</param>
public sealed record VisualStyleProfile(
    StyleCategory<MotionLevel> Motion,
    StyleCategory<ExposureStyle> Exposure,
    StyleCategory<PaletteStyle> Palette,
    StyleCategory<VisualHookKind> Hook)
{
    /// <summary>Получает интенсивность движения с уверенностью анализатора.</summary>
    public StyleCategory<MotionLevel> Motion { get; } = Motion ?? throw new ArgumentNullException(nameof(Motion));

    /// <summary>Получает характер экспозиции с уверенностью анализатора.</summary>
    public StyleCategory<ExposureStyle> Exposure { get; } = Exposure ?? throw new ArgumentNullException(nameof(Exposure));

    /// <summary>Получает характер палитры с уверенностью анализатора.</summary>
    public StyleCategory<PaletteStyle> Palette { get; } = Palette ?? throw new ArgumentNullException(nameof(Palette));

    /// <summary>Получает архетип первого визуального hook с уверенностью анализатора.</summary>
    public StyleCategory<VisualHookKind> Hook { get; } = Hook ?? throw new ArgumentNullException(nameof(Hook));
}

/// <summary>Описывает безопасное расположение субтитров.</summary>
/// <param name="Layout">Расположение субтитров; <see langword="null" /> недопустим.</param>
public sealed record CaptionStyleProfile(StyleCategory<CaptionLayout> Layout)
{
    /// <summary>Получает расположение субтитров с уверенностью анализатора.</summary>
    public StyleCategory<CaptionLayout> Layout { get; } = Layout ?? throw new ArgumentNullException(nameof(Layout));
}

/// <summary>Описывает преобладающий поддерживаемый переход.</summary>
/// <param name="DominantKind">Преобладающий вид перехода; <see langword="null" /> недопустим.</param>
public sealed record TransitionStyleProfile(StyleCategory<TransitionKind> DominantKind)
{
    /// <summary>Получает преобладающий вид перехода с уверенностью анализатора.</summary>
    public StyleCategory<TransitionKind> DominantKind { get; } = DominantKind ?? throw new ArgumentNullException(nameof(DominantKind));
}

/// <summary>
/// Описывает безопасные целевые аудиопараметры монтажа.
/// </summary>
public sealed record AudioStyleProfile
{
    /// <summary>Минимальная допустимая целевая интегральная громкость в LUFS.</summary>
    public const decimal MinimumTargetLoudnessLufs = -70m;

    /// <summary>Максимальная допустимая целевая интегральная громкость в LUFS.</summary>
    public const decimal MaximumTargetLoudnessLufs = -5m;

    /// <summary>Минимальный допустимый true peak в dBTP.</summary>
    public const decimal MinimumTruePeakDbtp = -9m;

    /// <summary>Максимальный допустимый true peak в dBTP.</summary>
    public const decimal MaximumAllowedTruePeakDbtp = -1m;

    /// <summary>Получает целевую интегральную громкость в LUFS.</summary>
    public StyleMetric TargetLoudnessLufs { get; }

    /// <summary>Получает максимальный true peak в dBTP.</summary>
    public StyleMetric MaximumTruePeakDbtp { get; }

    /// <summary>
    /// Создаёт проверенную секцию целевых аудиопараметров.
    /// </summary>
    /// <param name="targetLoudnessLufs">Наблюдение целевой громкости от <c>-70</c> до <c>-5</c> LUFS; <see langword="null" /> недопустим.</param>
    /// <param name="maximumTruePeakDbtp">Наблюдение true peak от <c>-9</c> до <c>-1</c> dBTP; <see langword="null" /> недопустим.</param>
    public AudioStyleProfile(StyleMetric targetLoudnessLufs, StyleMetric maximumTruePeakDbtp)
    {
        ValidateRange(
            targetLoudnessLufs,
            MinimumTargetLoudnessLufs,
            MaximumTargetLoudnessLufs,
            nameof(targetLoudnessLufs));
        ValidateRange(
            maximumTruePeakDbtp,
            MinimumTruePeakDbtp,
            MaximumAllowedTruePeakDbtp,
            nameof(maximumTruePeakDbtp));

        TargetLoudnessLufs = targetLoudnessLufs;
        MaximumTruePeakDbtp = maximumTruePeakDbtp;
    }

    private static void ValidateRange(StyleMetric metric, decimal minimum, decimal maximum, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(metric, parameterName);
        if (metric.Value is decimal value && (value < minimum || value > maximum))
            throw new ArgumentOutOfRangeException(parameterName);
    }
}
