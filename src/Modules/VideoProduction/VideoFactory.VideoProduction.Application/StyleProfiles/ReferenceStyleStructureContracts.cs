using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using System.Security.Cryptography;
using System.Text;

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

    /// <summary>Представляет операцию, результат которой после прерывания нельзя безопасно определить или повторить.</summary>
    /// <param name="ErrorCode">Стабильный код операционного состояния; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Понятное описание необходимости ручного решения; <see langword="null" /> недопустимо.</param>
    public sealed record UnknownResult(string ErrorCode, string ErrorMessage) : ReferenceStyleStructureResult;
}

/// <summary>Состояние устойчивой операции структурного анализа Mimic.</summary>
public enum MimicAnalysisOperationStatus
{
    /// <summary>Намерение сохранено, но подтверждённый итог отсутствует.</summary>
    Started,

    /// <summary>Проверенный неизменяемый результат сохранён.</summary>
    Succeeded
}

/// <summary>Описывает намерение выполнить единственный вызов Mimic.</summary>
/// <param name="OperationKey">Стабильный lowercase SHA-256 ключ операции.</param>
/// <param name="ReferenceSha256">Lowercase SHA-256 байтов эталона.</param>
/// <param name="AnalyzerVersion">Закреплённая версия анализатора.</param>
/// <param name="ContractVersion">Закреплённая версия owned-контракта результата.</param>
/// <param name="ToolSchemaSha256">Lowercase SHA-256 закреплённой схемы инструмента.</param>
public sealed record MimicAnalysisOperationIntent(
    string OperationKey,
    string ReferenceSha256,
    string AnalyzerVersion,
    string ContractVersion,
    string ToolSchemaSha256);

/// <summary>Описывает сохранённую операцию Mimic.</summary>
/// <param name="Intent">Исходное неизменяемое намерение; <see langword="null" /> недопустимо.</param>
/// <param name="Status">Текущее устойчивое состояние.</param>
/// <param name="Result">Проверенный результат только для <c>Succeeded</c>; иначе <see langword="null" />.</param>
public sealed record MimicAnalysisOperation(
    MimicAnalysisOperationIntent Intent,
    MimicAnalysisOperationStatus Status,
    ReferenceStyleStructureResult.Succeeded? Result);

/// <summary>Результат атомарного сохранения намерения Mimic.</summary>
public abstract record BeginMimicAnalysisOperationResult
{
    private BeginMimicAnalysisOperationResult() { }

    /// <summary>Новое намерение сохранено до внешнего вызова.</summary>
    public sealed record Started : BeginMimicAnalysisOperationResult;

    /// <summary>Операция с тем же ключом уже существует.</summary>
    /// <param name="Operation">Существующая операция; <see langword="null" /> недопустима.</param>
    public sealed record Existing(MimicAnalysisOperation Operation) : BeginMimicAnalysisOperationResult;
}

/// <summary>Хранит намерения и подтверждённые результаты вызовов Mimic.</summary>
public interface IMimicAnalysisOperationStore
{
    /// <summary>Атомарно создаёт намерение либо возвращает ранее сохранённую операцию.</summary>
    /// <param name="intent">Неизменяемые входы операции; <see langword="null" /> недопустимы.</param>
    /// <param name="cancellationToken">Токен отмены операции хранения.</param>
    /// <returns>Разрешение начать вызов либо существующая операция.</returns>
    Task<BeginMimicAnalysisOperationResult> BeginAsync(
        MimicAnalysisOperationIntent intent,
        CancellationToken cancellationToken);

    /// <summary>Неизменяемо завершает ранее начатую операцию проверенным результатом.</summary>
    /// <param name="operationKey">Стабильный непустой ключ начатой операции.</param>
    /// <param name="result">Проверенный успешный результат; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены операции хранения.</param>
    Task CompleteAsync(
        string operationKey,
        ReferenceStyleStructureResult.Succeeded result,
        CancellationToken cancellationToken);

    /// <summary>Удаляет незавершённое намерение после достоверно известного результата без внешнего side effect.</summary>
    /// <param name="operationKey">Стабильный непустой ключ начатой операции.</param>
    /// <param name="cancellationToken">Токен отмены операции хранения.</param>
    Task AbandonAsync(string operationKey, CancellationToken cancellationToken);
}

/// <summary>Строит стабильную идентичность вызова из закреплённых входов.</summary>
public static class MimicAnalysisOperationKey
{
    /// <summary>Создаёт lowercase SHA-256 ключ из эталона, версии анализатора и версий контрактов.</summary>
    /// <param name="referenceSha256">Lowercase SHA-256 байтов эталона.</param>
    /// <param name="analyzerVersion">Закреплённая версия анализатора.</param>
    /// <param name="contractVersion">Закреплённая версия owned-контракта.</param>
    /// <param name="toolSchemaSha256">Lowercase SHA-256 закреплённой схемы инструмента.</param>
    /// <returns>Стабильный lowercase SHA-256 ключ операции.</returns>
    public static string Create(
        string referenceSha256,
        string analyzerVersion,
        string contractVersion,
        string toolSchemaSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(referenceSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(analyzerVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(contractVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolSchemaSha256);
        byte[] canonical = Encoding.UTF8.GetBytes(
            $"mimic-analysis\n{referenceSha256}\n{analyzerVersion}\n{contractVersion}\n{toolSchemaSha256}");
        return Convert.ToHexStringLower(SHA256.HashData(canonical));
    }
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
