using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Описывает назначение уменьшенного репрезентативного кадра.</summary>
public enum StyleReferenceFramePurpose
{
    /// <summary>Кадр из первого монтажного плана.</summary>
    Opening,

    /// <summary>Кадр из типичного монтажного плана.</summary>
    Typical,

    /// <summary>Кадр около подтверждённого перехода.</summary>
    Transition
}

/// <summary>Описывает безопасно опубликованный уменьшенный кадр без абсолютного пути.</summary>
/// <param name="RelativePath">Безопасный относительный путь кадра; <see langword="null" /> недопустим.</param>
/// <param name="TimestampMicroseconds">Положение кадра в эталоне в микросекундах.</param>
/// <param name="WidthPixels">Ширина кадра в пикселях.</param>
/// <param name="HeightPixels">Высота кадра в пикселях.</param>
/// <param name="Sha256">SHA-256 кадра в lowercase hex; <see langword="null" /> недопустим.</param>
/// <param name="Purpose">Назначение кадра.</param>
public sealed record StyleReferenceFrame(
    string RelativePath,
    long TimestampMicroseconds,
    int WidthPixels,
    int HeightPixels,
    string Sha256,
    StyleReferenceFramePurpose Purpose);

/// <summary>Содержит объективную часть профиля и опубликованные репрезентативные кадры.</summary>
/// <param name="Pacing">Измеренный ритм; <see langword="null" /> недопустим.</param>
/// <param name="Speech">Измеренные речевые характеристики; <see langword="null" /> недопустим.</param>
/// <param name="Visual">Измеренные визуальные характеристики; <see langword="null" /> недопустим.</param>
/// <param name="Captions">Измеренное расположение субтитров; <see langword="null" /> недопустим.</param>
/// <param name="Transitions">Измеренный преобладающий переход; <see langword="null" /> недопустим.</param>
/// <param name="Audio">Измеренные аудиопараметры; <see langword="null" /> недопустим.</param>
/// <param name="Provenance">Непустое происхождение измерений; элементы <see langword="null" /> недопустимы.</param>
/// <param name="Frames">Опубликованные кадры; пустой список допустим, <see langword="null" /> недопустим.</param>
public sealed record StyleReferenceAnalysis(
    PacingStyleProfile Pacing,
    SpeechStyleProfile Speech,
    VisualStyleProfile Visual,
    CaptionStyleProfile Captions,
    TransitionStyleProfile Transitions,
    AudioStyleProfile Audio,
    ImmutableArray<StyleProfileProvenance> Provenance,
    ImmutableArray<StyleReferenceFrame> Frames);

/// <summary>Задаёт локальный эталон для объективного анализа.</summary>
/// <param name="FilePath">Путь к существующему локальному видео; <see langword="null" /> недопустим.</param>
/// <param name="ReferenceSha256">SHA-256 эталона в lowercase hex; <see langword="null" /> недопустим.</param>
/// <param name="FrameOutputRoot">Доверенный корень публикации кадров или <see langword="null" />, если кадры не запрошены.</param>
/// <param name="FrameRelativeDirectory">Безопасный относительный каталог внутри <paramref name="FrameOutputRoot" /> или <see langword="null" />, если кадры не запрошены.</param>
/// <param name="VisualFramesOnly">Для обновления оформления извлекаются только визуальные данные; речь и аудио не анализируются повторно.</param>
public sealed record StyleReferenceAnalysisRequest(
    string FilePath,
    string ReferenceSha256,
    string? FrameOutputRoot = null,
    string? FrameRelativeDirectory = null,
    bool VisualFramesOnly = false);

/// <summary>Задаёт вход локального CV-анализа эталона.</summary>
/// <param name="FilePath">Путь к существующему локальному видео; <see langword="null" /> недопустим.</param>
/// <param name="FrameTimestampsMicroseconds">Ограниченный список позиций кадров в микросекундах; <see langword="null" /> недопустим.</param>
/// <param name="HardCutCount">Подтверждённое число жёстких склеек.</param>
public sealed record StyleReferenceCvRequest(
    string FilePath,
    IReadOnlyList<long> FrameTimestampsMicroseconds,
    int HardCutCount);

/// <summary>Содержит безопасные агрегированные CV-признаки без кадров и OCR-текста.</summary>
/// <param name="Exposure">Характер экспозиции; <see langword="null" /> недопустим.</param>
/// <param name="Palette">Характер палитры; <see langword="null" /> недопустим.</param>
/// <param name="Captions">Расположение субтитров; <see langword="null" /> недопустим.</param>
/// <param name="Transitions">Преобладающий переход; <see langword="null" /> недопустим.</param>
/// <param name="AnalyzerVersion">Версия CV-worker; <see langword="null" /> недопустим.</param>
public sealed record StyleReferenceCvAnalysis(
    StyleCategory<ExposureStyle> Exposure,
    StyleCategory<PaletteStyle> Palette,
    StyleCategory<CaptionLayout> Captions,
    StyleCategory<TransitionKind> Transitions,
    string AnalyzerVersion);

/// <summary>Представляет типизированный итог локального CV-анализа.</summary>
public abstract record StyleReferenceCvResult
{
    private StyleReferenceCvResult()
    {
    }

    /// <summary>Представляет успешно завершённый CV-анализ.</summary>
    /// <param name="Analysis">Агрегированные признаки; <see langword="null" /> недопустим.</param>
    public sealed record Succeeded(StyleReferenceCvAnalysis Analysis) : StyleReferenceCvResult;

    /// <summary>Представляет ожидаемую ошибку CV-адаптера.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Исходное диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : StyleReferenceCvResult;

    /// <summary>Представляет отменённый CV-анализ.</summary>
    /// <param name="ErrorCode">Стабильный код отмены; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : StyleReferenceCvResult;
}

/// <summary>Извлекает локальные CV-признаки без передачи пользовательских данных в облако.</summary>
public interface IStyleReferenceCvAnalyzer
{
    /// <summary>Анализирует ограниченный набор кадров эталона с поддержкой отмены.</summary>
    Task<StyleReferenceCvResult> AnalyzeAsync(
        StyleReferenceCvRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Представляет типизированный итог локального анализа эталона.</summary>
public abstract record StyleReferenceAnalysisResult
{
    private StyleReferenceAnalysisResult()
    {
    }

    /// <summary>Представляет успешно завершённый анализ.</summary>
    /// <param name="Analysis">Объективный результат; <see langword="null" /> недопустим.</param>
    public sealed record Succeeded(StyleReferenceAnalysis Analysis) : StyleReferenceAnalysisResult;

    /// <summary>Представляет ожидаемую ошибку адаптера.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Исходное диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : StyleReferenceAnalysisResult;

    /// <summary>Представляет отменённый анализ без опубликованного результата.</summary>
    /// <param name="ErrorCode">Стабильный код отмены; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : StyleReferenceAnalysisResult;
}

/// <summary>Строит объективную часть профиля эталонного ролика без облачных вызовов.</summary>
public interface IStyleReferenceAnalyzer
{
    /// <summary>Анализирует эталон с поддержкой отмены долгих операций.</summary>
    /// <param name="request">Проверенный локальный запрос; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Типизированный успешный, ошибочный или отменённый результат.</returns>
    Task<StyleReferenceAnalysisResult> AnalyzeAsync(
        StyleReferenceAnalysisRequest request,
        CancellationToken cancellationToken);
}
