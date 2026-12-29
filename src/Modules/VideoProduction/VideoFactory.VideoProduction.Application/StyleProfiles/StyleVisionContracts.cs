using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Описывает уменьшенный JPEG-кадр для облачной классификации без файлового пути.</summary>
/// <param name="JpegBytes">Содержимое JPEG; пустое значение недопустимо.</param>
/// <param name="TimestampMicroseconds">Положение кадра в эталоне в микросекундах.</param>
/// <param name="WidthPixels">Ширина кадра в пикселях.</param>
/// <param name="HeightPixels">Высота кадра в пикселях.</param>
/// <param name="Sha256">SHA-256 кадра в lowercase hex; <see langword="null" /> недопустим.</param>
/// <param name="Purpose">Назначение кадра.</param>
public sealed record StyleVisionFrame(
    ReadOnlyMemory<byte> JpegBytes,
    long TimestampMicroseconds,
    int WidthPixels,
    int HeightPixels,
    string Sha256,
    StyleReferenceFramePurpose Purpose);

/// <summary>Задаёт ограниченный вход облачной классификации стиля.</summary>
/// <param name="ReferenceSha256">SHA-256 эталона в lowercase hex; <see langword="null" /> недопустим.</param>
/// <param name="Frames">До восьми уменьшенных JPEG-кадров; <see langword="null" /> недопустим.</param>
/// <param name="LocalAnalysis">Локальные агрегаты и категории или <see langword="null" />, если CV-анализ недоступен.</param>
/// <param name="ReferenceDurationMicroseconds">Длительность эталона для нормализованных областей или <see langword="null"/> в прежних запросах.</param>
public sealed record StyleVisionRequest(
    string ReferenceSha256,
    ImmutableArray<StyleVisionFrame> Frames,
    StyleReferenceCvAnalysis? LocalAnalysis,
    long? ReferenceDurationMicroseconds = null);

/// <summary>Содержит проверенное нейтральное значение категории и confidence провайдера.</summary>
/// <param name="Value">Значение из закрытого набора; <see langword="null" /> недопустимо.</param>
/// <param name="ConfidenceFraction">Уверенность от 0 до 1 включительно.</param>
public sealed record StyleVisionProviderCategory(string Value, decimal ConfidenceFraction);

/// <summary>Содержит проверенные provider-neutral признаки облачного анализа.</summary>
/// <param name="Captions">Расположение субтитров; <see langword="null" /> недопустимо.</param>
/// <param name="Palette">Характер палитры; <see langword="null" /> недопустим.</param>
/// <param name="Transition">Преобладающий переход; <see langword="null" /> недопустим.</param>
/// <param name="VisualHook">Архетип первого кадра; <see langword="null" /> недопустим.</param>
/// <param name="CaptionAppearance">Оформление субтитров либо <see langword="null"/>, если не распознано.</param>
public sealed record StyleVisionProviderAnalysis(
    StyleVisionProviderCategory Captions,
    StyleVisionProviderCategory Palette,
    StyleVisionProviderCategory Transition,
    StyleVisionProviderCategory VisualHook,
    CaptionAppearance? CaptionAppearance = null);

/// <summary>Оценивает стоимость вызова без выполнения сетевого запроса.</summary>
/// <param name="EstimatedCostUsd">Консервативная оценка стоимости в долларах США.</param>
/// <param name="Provider">Стабильное имя провайдера; <see langword="null" /> недопустимо.</param>
/// <param name="Model">Имя модели; <see langword="null" /> недопустимо.</param>
public sealed record StyleVisionCostEstimate(decimal EstimatedCostUsd, string Provider, string Model);

/// <summary>Содержит известные счётчики вызова и его фактическую стоимость.</summary>
/// <param name="PromptTokens">Общее число входных токенов.</param>
/// <param name="PromptCacheHitTokens">Число входных токенов из кэша.</param>
/// <param name="PromptCacheMissTokens">Число входных токенов без кэша.</param>
/// <param name="CompletionTokens">Число выходных токенов.</param>
/// <param name="ActualCostUsd">Фактическая стоимость вызова в долларах США.</param>
public sealed record StyleVisionUsage(
    int PromptTokens,
    int PromptCacheHitTokens,
    int PromptCacheMissTokens,
    int CompletionTokens,
    decimal ActualCostUsd);

/// <summary>Представляет типизированный итог облачной классификации стиля.</summary>
public abstract record StyleVisionResult
{
    private StyleVisionResult()
    {
    }

    /// <summary>Представляет успешно проверенный результат.</summary>
    /// <param name="Analysis">Категориальные признаки; <see langword="null" /> недопустимы.</param>
    /// <param name="Usage">Счётчики и стоимость; <see langword="null" /> недопустимы.</param>
    public sealed record Succeeded(StyleVisionProviderAnalysis Analysis, StyleVisionUsage Usage) : StyleVisionResult;

    /// <summary>Представляет синтаксически или семантически некорректный ответ.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="Diagnostic">Безопасная диагностика без токена; <see langword="null" /> недопустима.</param>
    /// <param name="Usage">Известные счётчики и стоимость или <see langword="null" />, если envelope не удалось проверить.</param>
    public sealed record MalformedResponse(
        string ErrorCode,
        string Diagnostic,
        StyleVisionUsage? Usage) : StyleVisionResult;

    /// <summary>Представляет явный отказ модели обрабатывать запрос.</summary>
    /// <param name="ErrorCode">Стабильный код отказа; <see langword="null" /> недопустим.</param>
    /// <param name="Diagnostic">Безопасная диагностика без токена; <see langword="null" /> недопустима.</param>
    /// <param name="Usage">Известные счётчики и стоимость или <see langword="null" />, если они отсутствуют.</param>
    public sealed record Refused(
        string ErrorCode,
        string Diagnostic,
        StyleVisionUsage? Usage) : StyleVisionResult;

    /// <summary>Представляет временную ошибку транспорта или провайдера.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="Diagnostic">Безопасная диагностика без токена; <see langword="null" /> недопустима.</param>
    /// <param name="StatusCode">HTTP status code или <see langword="null" />, если ответ не получен.</param>
    /// <param name="Usage">Известные счётчики и стоимость или <see langword="null" />, если они отсутствуют.</param>
    public sealed record TransientFailure(
        string ErrorCode,
        string Diagnostic,
        int? StatusCode,
        StyleVisionUsage? Usage) : StyleVisionResult;

    /// <summary>Представляет истечение внутреннего лимита времени.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="Diagnostic">Безопасная диагностика без токена; <see langword="null" /> недопустима.</param>
    /// <param name="Usage">Известные счётчики и стоимость или <see langword="null" />, если они отсутствуют.</param>
    public sealed record TimedOut(
        string ErrorCode,
        string Diagnostic,
        StyleVisionUsage? Usage) : StyleVisionResult;

    /// <summary>Представляет постоянную ошибку запроса или провайдера.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="Diagnostic">Безопасная диагностика без токена; <see langword="null" /> недопустима.</param>
    /// <param name="StatusCode">HTTP status code или <see langword="null" />, если ответ не получен.</param>
    /// <param name="Usage">Известные счётчики и стоимость или <see langword="null" />, если они отсутствуют.</param>
    public sealed record PermanentFailure(
        string ErrorCode,
        string Diagnostic,
        int? StatusCode,
        StyleVisionUsage? Usage) : StyleVisionResult;
}

/// <summary>Классифицирует визуальный стиль через внешний provider-neutral seam.</summary>
public interface IStyleVisionProvider
{
    /// <summary>Консервативно оценивает стоимость без выполнения HTTP-вызова.</summary>
    /// <param name="request">Данные эталона; <see langword="null" /> недопустимы.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    /// <returns>Нейтральная оценка стоимости.</returns>
    Task<StyleVisionCostEstimate> EstimateCostAsync(
        StyleVisionRequest request,
        CancellationToken cancellationToken);

    /// <summary>Анализирует ограниченный набор кадров с поддержкой отмены вызывающей стороны.</summary>
    /// <param name="request">Данные эталона без абсолютных путей; <see langword="null" /> недопустимы.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    /// <returns>Типизированный результат провайдера.</returns>
    Task<StyleVisionResult> AnalyzeAsync(
        StyleVisionRequest request,
        CancellationToken cancellationToken);
}
