using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.Critique;

/// <summary>Задаёт проверенный render-output и профиль для оценки сходства стиля.</summary>
/// <param name="JobId">Идентификатор задания.</param>
/// <param name="VariantId">Идентификатор варианта.</param>
/// <param name="StyleProfile">Неизменяемый профиль V3; <see langword="null" /> недопустим.</param>
/// <param name="RenderArtifact">Описание render-output; <see langword="null" /> недопустимо.</param>
/// <param name="RenderFilePath">Абсолютный локальный путь к MP4; <see langword="null" /> недопустим.</param>
public sealed record StyleSimilarityCritiqueRequest(
    JobId JobId,
    VariantId VariantId,
    StyleProfile StyleProfile,
    ArtifactRecord RenderArtifact,
    string RenderFilePath);

/// <summary>Представляет типизированный итог оценки и публикации Style Similarity.</summary>
public abstract record StyleSimilarityCritiqueResult
{
    private StyleSimilarityCritiqueResult()
    {
    }

    /// <summary>Представляет опубликованный отчёт.</summary>
    /// <param name="ArtifactId">Идентификатор отчёта.</param>
    /// <param name="Sha256">SHA-256 опубликованного JSON.</param>
    /// <param name="Score">Итоговый балл от <c>0</c> до <c>100</c>.</param>
    /// <param name="VisualQualityVerdict">Отдельный визуальный итог Passed, Failed или Inconclusive при недостатке данных; не влияет на TechnicalCorrectness.</param>
    public sealed record Published(
        ArtifactId ArtifactId,
        string Sha256,
        decimal Score,
        string VisualQualityVerdict) : StyleSimilarityCritiqueResult;

    /// <summary>Представляет ожидаемую ошибку анализа или публикации.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки.</param>
    /// <param name="ErrorMessage">Исходная диагностика.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : StyleSimilarityCritiqueResult;

    /// <summary>Представляет отменённую операцию.</summary>
    /// <param name="ErrorCode">Стабильный код отмены.</param>
    /// <param name="ErrorMessage">Диагностика отмены.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : StyleSimilarityCritiqueResult;
}

/// <summary>Анализирует render-output и атомарно публикует Style Similarity.</summary>
public interface IStyleSimilarityCritique
{
    /// <summary>Оценивает сходство результата с зафиксированным эталоном профиля.</summary>
    /// <param name="request">Проверенный контекст оценки; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Опубликованный, ошибочный или отменённый результат.</returns>
    Task<StyleSimilarityCritiqueResult> EvaluateAndPublishAsync(
        StyleSimilarityCritiqueRequest request,
        CancellationToken cancellationToken);
}
