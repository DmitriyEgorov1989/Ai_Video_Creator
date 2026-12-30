using VideoFactory.VideoProduction.Application.Ai;

namespace VideoFactory.VideoProduction.Application.Pipeline;

/// <summary>
/// Определяет классификацию результата одного этапа.
/// </summary>
public enum StageExecutionKind
{
    /// <summary>Этап завершён успешно.</summary>
    Completed,

    /// <summary>Ошибка временная, этап можно повторить.</summary>
    Retryable,

    /// <summary>Ошибка постоянная, повтор не поможет.</summary>
    Permanent,

    /// <summary>Этап отменён.</summary>
    Cancelled,

    /// <summary>Этап ожидает подтверждения пользователя.</summary>
    WaitingForApproval,

    /// <summary>Этап ожидает восстановления доступа к AI; причина сохранена в попытке операции.</summary>
    WaitingForAi
}

/// <summary>Определяет переход после успешного завершения этапа.</summary>
public enum StageCompletionAction
{
    /// <summary>Продолжить обычную последовательность этапов.</summary>
    Advance,

    /// <summary>Вернуть задание из Critique к Rendering новой ревизии.</summary>
    Remount
}

/// <summary>
/// Результат выполнения этапа с исходной диагностикой.
/// </summary>
/// <param name="Kind">Классификация результата.</param>
/// <param name="ErrorCode">Исходный код ошибки или <see langword="null"/>.</param>
/// <param name="ErrorMessage">Исходное сообщение ошибки или <see langword="null"/>.</param>
/// <param name="EstimatedCostUsd">Оценочная стоимость ожидающего подтверждения вызова в долларах США или <see langword="null"/>.</param>
/// <param name="ApprovalVersion">Версия сохранённого запроса подтверждения или <see langword="null"/>.</param>
/// <param name="CompletionAction">Переход после успешного завершения; для ошибок должен быть <see cref="StageCompletionAction.Advance"/>.</param>
/// <param name="AiOperation">Попытка ожидающей AI-операции; null для остальных результатов.</param>
public sealed record StageExecutionResult(
    StageExecutionKind Kind,
    string? ErrorCode,
    string? ErrorMessage,
    decimal? EstimatedCostUsd = null,
    int? ApprovalVersion = null,
    StageCompletionAction CompletionAction = StageCompletionAction.Advance,
    AiOperationReference? AiOperation = null)
{
    /// <summary>Создаёт ожидание только для сохранённого отказа квоты или авторизации; иной ответ считается постоянной ошибкой.</summary>
    public static StageExecutionResult WaitingForAi(AiReply reply) =>
        reply.Operation is not null && reply.Failure?.Kind is AiFailureKind.QuotaExceeded or AiFailureKind.AuthenticationRequired
            ? new(StageExecutionKind.WaitingForAi, reply.Failure.Code, reply.Failure.Message, AiOperation: reply.Operation)
            : Permanent(reply.Failure?.Code ?? "ai.wait_invalid", reply.Failure?.Message ?? "AI wait requires a persisted failure.");
    /// <summary>Создаёт успешный результат.</summary>
    public static StageExecutionResult Success(
        string? code = null,
        string? message = null,
        StageCompletionAction completionAction = StageCompletionAction.Advance) =>
        new(StageExecutionKind.Completed, code, message, CompletionAction: completionAction);

    /// <summary>Создаёт результат временной ошибки.</summary>
    public static StageExecutionResult Retryable(string code, string message) =>
        new(StageExecutionKind.Retryable, code, message);

    /// <summary>Создаёт результат постоянной ошибки.</summary>
    public static StageExecutionResult Permanent(string code, string message) =>
        new(StageExecutionKind.Permanent, code, message);

    /// <summary>Создаёт результат отмены.</summary>
    public static StageExecutionResult Cancelled(string? code, string? message) =>
        new(StageExecutionKind.Cancelled, code, message);

    /// <summary>Создаёт результат ожидания подтверждения стоимости.</summary>
    public static StageExecutionResult WaitingForApproval(
        string code,
        string message,
        decimal estimatedCostUsd,
        int? approvalVersion) =>
        new(StageExecutionKind.WaitingForApproval, code, message, estimatedCostUsd, approvalVersion);
}
