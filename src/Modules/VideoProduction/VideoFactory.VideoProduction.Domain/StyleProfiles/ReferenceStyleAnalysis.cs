using System.Collections.Immutable;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>Определяет грубую категорию движения внутри уже выделенного hard-cut плана.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ReferenceMotionCategory>))]
public enum ReferenceMotionCategory
{
    /// <summary>Движение не подтверждено.</summary>
    Unknown,
    /// <summary>Кадр остаётся статичным.</summary>
    Static,
    /// <summary>Обнаружено панорамирование без сохранения точного вектора.</summary>
    Pan,
    /// <summary>Обнаружено масштабирование без сохранения точного коэффициента.</summary>
    Zoom,
    /// <summary>Обнаружено сочетание панорамирования и масштабирования без точных параметров.</summary>
    ZoomPan
}

/// <summary>Определяет доступность измерения captions в эталонном видео.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ReferenceCaptionAvailabilityStatus>))]
public enum ReferenceCaptionAvailabilityStatus
{
    /// <summary>Измеритель captions недоступен и не заменяется выдуманным результатом.</summary>
    Unavailable
}

/// <summary>Определяет проверенную причину недоступности измерения captions.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ReferenceCaptionUnavailableReason>))]
public enum ReferenceCaptionUnavailableReason
{
    /// <summary>Используемый Mimic OCR не поддерживается на Windows.</summary>
    WindowsOcrUnavailable
}

/// <summary>Описывает технические metadata эталона без пути к исходному файлу.</summary>
/// <param name="DurationMilliseconds">Положительная длительность в миллисекундах.</param>
/// <param name="Width">Положительная ширина в пикселях.</param>
/// <param name="Height">Положительная высота в пикселях.</param>
/// <param name="FrameRate">Положительная рациональная частота кадров.</param>
public sealed record ReferenceMediaMetadata(
    long DurationMilliseconds,
    int Width,
    int Height,
    FrameRate FrameRate)
{
    /// <summary>Получает длительность эталона в миллисекундах.</summary>
    public long DurationMilliseconds { get; } = DurationMilliseconds > 0
        ? DurationMilliseconds
        : throw new ArgumentOutOfRangeException(nameof(DurationMilliseconds));

    /// <summary>Получает ширину эталона в пикселях.</summary>
    public int Width { get; } = Width > 0 ? Width : throw new ArgumentOutOfRangeException(nameof(Width));

    /// <summary>Получает высоту эталона в пикселях.</summary>
    public int Height { get; } = Height > 0 ? Height : throw new ArgumentOutOfRangeException(nameof(Height));

    /// <summary>Получает частоту кадров эталона.</summary>
    public FrameRate FrameRate { get; } = FrameRate.IsValid
        ? FrameRate
        : throw new ArgumentOutOfRangeException(nameof(FrameRate));
}

/// <summary>Описывает hard-cut план эталона в нормализованном времени.</summary>
public sealed record ReferenceStyleShot
{
    /// <summary>Получает начало плана как долю длительности от <c>0</c> до <c>1</c>.</summary>
    public decimal StartFraction { get; }

    /// <summary>Получает конец плана как долю длительности от <c>0</c> до <c>1</c>.</summary>
    public decimal EndFraction { get; }

    /// <summary>Получает грубую категорию движения без точных motion-параметров.</summary>
    public ReferenceMotionCategory Motion { get; }

    /// <summary>Создаёт проверенное описание hard-cut плана.</summary>
    /// <param name="startFraction">Начало плана как доля длительности.</param>
    /// <param name="endFraction">Конец плана как доля длительности.</param>
    /// <param name="motion">Грубая категория движения.</param>
    [JsonConstructor]
    public ReferenceStyleShot(decimal startFraction, decimal endFraction, ReferenceMotionCategory motion)
    {
        if (startFraction is < 0m or >= 1m) throw new ArgumentOutOfRangeException(nameof(startFraction));
        if (endFraction is <= 0m or > 1m || endFraction <= startFraction)
            throw new ArgumentOutOfRangeException(nameof(endFraction));
        if (!Enum.IsDefined(motion)) throw new ArgumentOutOfRangeException(nameof(motion));
        StartFraction = startFraction;
        EndFraction = endFraction;
        Motion = motion;
    }
}

/// <summary>Описывает недоступность captions без текста и геометрии.</summary>
/// <param name="Status">Состояние доступности.</param>
/// <param name="Reason">Проверенная причина недоступности.</param>
public sealed record ReferenceCaptionAvailability(
    ReferenceCaptionAvailabilityStatus Status,
    ReferenceCaptionUnavailableReason Reason);

/// <summary>Представляет owned V3-обёртку над разрешёнными измерениями Mimic.</summary>
public sealed record ReferenceStyleAnalysis
{
    /// <summary>Получает технические metadata эталона.</summary>
    public ReferenceMediaMetadata Metadata { get; }

    /// <summary>Получает непустые последовательные hard-cut планы в долях длительности.</summary>
    public ImmutableArray<ReferenceStyleShot> Shots { get; }

    /// <summary>Получает BPM без raw beat timestamps.</summary>
    public StyleMetric BeatsPerMinute { get; }

    /// <summary>Получает явное состояние недоступности captions.</summary>
    public ReferenceCaptionAvailability Captions { get; }

    /// <summary>Создаёт проверенную обёртку измерений эталона.</summary>
    /// <param name="metadata">Технические metadata; <see langword="null" /> недопустимы.</param>
    /// <param name="shots">Непустые последовательные планы; элементы <see langword="null" /> недопустимы.</param>
    /// <param name="beatsPerMinute">BPM; <see langword="null" /> недопустим.</param>
    /// <param name="captions">Состояние captions; <see langword="null" /> недопустимо.</param>
    [JsonConstructor]
    public ReferenceStyleAnalysis(
        ReferenceMediaMetadata metadata,
        ImmutableArray<ReferenceStyleShot> shots,
        StyleMetric beatsPerMinute,
        ReferenceCaptionAvailability captions)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(beatsPerMinute);
        ArgumentNullException.ThrowIfNull(captions);
        if (beatsPerMinute.Value is decimal bpm && bpm <= 0m)
            throw new ArgumentOutOfRangeException(nameof(beatsPerMinute));
        if (shots.IsDefaultOrEmpty || shots.Any(shot => shot is null))
            throw new ArgumentException("At least one reference shot is required.", nameof(shots));
        decimal expectedStart = 0m;
        foreach (ReferenceStyleShot shot in shots)
        {
            if (shot.StartFraction != expectedStart)
                throw new ArgumentException("Reference shots must be contiguous.", nameof(shots));
            expectedStart = shot.EndFraction;
        }
        if (expectedStart != 1m)
            throw new ArgumentException("Reference shots must cover the complete normalized timeline.", nameof(shots));

        Metadata = metadata;
        Shots = shots;
        BeatsPerMinute = beatsPerMinute;
        Captions = captions;
    }
}
