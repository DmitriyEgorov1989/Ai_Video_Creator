using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт локальный эталон для структурного анализа монтажного стиля.</summary>
/// <param name="FilePath">Абсолютный путь к проверенному локальному видео; <see langword="null" /> недопустим.</param>
/// <param name="SessionId">Идентификатор intake-сессии или пустой GUID для прямого вызова adapter.</param>
/// <param name="ReferenceArtifactId">Идентификатор эталона или пустое значение для прямого вызова adapter.</param>
/// <param name="ReferenceSha256">Ожидаемый SHA-256 эталона или <see langword="null" /> для прямого вызова adapter.</param>
public sealed record ReferenceStyleStructureRequest(
    string FilePath,
    Guid SessionId = default,
    ArtifactId ReferenceArtifactId = default,
    string? ReferenceSha256 = null);

/// <summary>Описывает закреплённые версии Mimic и проверенный эталон без provider DTO.</summary>
public sealed record ReferenceStyleStructureProvenance
{
    /// <summary>Получает версию Mimic analyzer.</summary>
    public string AnalyzerVersion { get; }

    /// <summary>Получает полный lowercase hex commit закреплённого Mimic package.</summary>
    public string CommitSha { get; }

    /// <summary>Получает SHA-256 разрешённой tool schema в lowercase hex.</summary>
    public string ToolSchemaSha256 { get; }

    /// <summary>Получает SHA-256 фактически проанализированного эталона в lowercase hex.</summary>
    public string ReferenceSha256 { get; }

    /// <summary>Создаёт проверенное описание происхождения структурного анализа.</summary>
    /// <param name="analyzerVersion">Непустая безопасная версия анализатора; <see langword="null" /> недопустима.</param>
    /// <param name="commitSha">Полный commit SHA в lowercase hex; <see langword="null" /> недопустим.</param>
    /// <param name="toolSchemaSha256">SHA-256 tool schema в lowercase hex; <see langword="null" /> недопустим.</param>
    /// <param name="referenceSha256">SHA-256 эталона в lowercase hex; <see langword="null" /> недопустим.</param>
    public ReferenceStyleStructureProvenance(
        string analyzerVersion,
        string commitSha,
        string toolSchemaSha256,
        string referenceSha256)
    {
        if (string.IsNullOrWhiteSpace(analyzerVersion) || analyzerVersion.Length > 128)
            throw new ArgumentException("Analyzer version is invalid.", nameof(analyzerVersion));
        ValidateHash(commitSha, nameof(commitSha), 40, 64);
        ValidateHash(toolSchemaSha256, nameof(toolSchemaSha256), 64);
        ValidateHash(referenceSha256, nameof(referenceSha256), 64);
        AnalyzerVersion = analyzerVersion;
        CommitSha = commitSha;
        ToolSchemaSha256 = toolSchemaSha256;
        ReferenceSha256 = referenceSha256;
    }

    private static void ValidateHash(string value, string parameterName, params int[] lengths)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (!lengths.Contains(value.Length)
            || value.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("Hash has an invalid lowercase hexadecimal representation.", parameterName);
    }
}

/// <summary>Представляет типизированный итог структурного анализа эталона.</summary>
public abstract record ReferenceStyleStructureResult
{
    private ReferenceStyleStructureResult()
    {
    }

    /// <summary>Представляет успешно завершённый структурный анализ.</summary>
    /// <param name="Analysis">Owned-измерения эталона; <see langword="null" /> недопустимы.</param>
    /// <param name="Provenance">Проверенные версии и hashes анализа; <see langword="null" /> недопустимы.</param>
    public sealed record Succeeded(
        ReferenceStyleAnalysis Analysis,
        ReferenceStyleStructureProvenance Provenance) : ReferenceStyleStructureResult;

    /// <summary>Представляет ожидаемую ошибку адаптера.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Исходное диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : ReferenceStyleStructureResult;

    /// <summary>Представляет анализ, остановленный отменой или общим лимитом времени.</summary>
    /// <param name="ErrorCode">Стабильный код остановки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : ReferenceStyleStructureResult;
}

/// <summary>Извлекает разрешённую структуру монтажного стиля без раскрытия MCP DTO.</summary>
public interface IReferenceStyleStructureAnalyzer
{
    /// <summary>Анализирует локальный эталон в пределах настроенного общего срока.</summary>
    /// <param name="request">Проверенный локальный запрос; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Типизированный успешный, ошибочный или остановленный результат.</returns>
    Task<ReferenceStyleStructureResult> AnalyzeAsync(
        ReferenceStyleStructureRequest request,
        CancellationToken cancellationToken);
}
