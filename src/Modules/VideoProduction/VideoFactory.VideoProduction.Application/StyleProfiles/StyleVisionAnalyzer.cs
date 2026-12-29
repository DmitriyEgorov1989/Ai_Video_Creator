using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Определяет тип ожидаемого сбоя управляемого vision-анализа.</summary>
public enum StyleVisionFailureKind
{
    /// <summary>Внутреннее состояние или cost ledger не позволяют продолжить.</summary>
    Internal,
    /// <summary>Ответ провайдера не соответствует контракту.</summary>
    MalformedResponse,
    /// <summary>Провайдер явно отказался обрабатывать запрос.</summary>
    Refused,
    /// <summary>Произошёл временный транспортный или HTTP-сбой.</summary>
    Transient,
    /// <summary>Истёк лимит времени провайдера.</summary>
    TimedOut,
    /// <summary>Произошёл постоянный HTTP-сбой.</summary>
    Permanent
}

/// <summary>Запрос управляемого анализа визуального стиля.</summary>
/// <param name="IntakeSessionId">Идентификатор intake-сессии.</param>
/// <param name="TelegramUserId">Идентификатор владельца Telegram.</param>
/// <param name="CostLimitUsd">Лимит стоимости в долларах США.</param>
/// <param name="ConfidenceThresholdFraction">Порог уверенности от 0 до 1 включительно.</param>
/// <param name="VisionRequest">Запрос провайдеру; <see langword="null" /> недопустим.</param>
public sealed record StyleVisionAnalyzerRequest(
    Guid IntakeSessionId,
    long TelegramUserId,
    decimal CostLimitUsd,
    decimal ConfidenceThresholdFraction,
    StyleVisionRequest VisionRequest);

/// <summary>Типизированный результат управляемого анализа.</summary>
public abstract record StyleVisionAnalyzerResult
{
    private StyleVisionAnalyzerResult() { }

    /// <summary>Анализ успешно завершён и стоимость сохранена.</summary>
    /// <param name="Analysis">Доменные категории; <see langword="null" /> недопустимы.</param>
    /// <param name="Usage">Фактические usage и стоимость; <see langword="null" /> недопустимы.</param>
    public sealed record Succeeded(
        StyleVisionAnalysis Analysis,
        StyleVisionUsage Usage,
        string Provider = "unknown",
        string Model = "unknown") : StyleVisionAnalyzerResult;

    /// <summary>До платного вызова требуется подтверждение пользователя.</summary>
    /// <param name="Estimate">Оценка провайдера; <see langword="null" /> недопустима.</param>
    /// <param name="AccumulatedActualCostUsd">Уже накопленная стоимость в долларах США.</param>
    /// <param name="CostLimitUsd">Лимит в долларах США.</param>
    /// <param name="ApprovalVersion">Версия сохранённого snapshot.</param>
    public sealed record CostApprovalRequired(
        StyleVisionCostEstimate Estimate,
        decimal AccumulatedActualCostUsd,
        decimal CostLimitUsd,
        int ApprovalVersion) : StyleVisionAnalyzerResult;

    /// <summary>Анализ завершён ожидаемой ошибкой.</summary>
    /// <param name="ErrorCode">Стабильный код; <see langword="null" /> недопустим.</param>
    /// <param name="Diagnostic">Безопасная диагностика; <see langword="null" /> недопустима.</param>
    /// <param name="Kind">Тип ожидаемого сбоя.</param>
    /// <param name="StatusCode">Исходный HTTP status code или <see langword="null" />, если HTTP-ответ отсутствует.</param>
    public sealed record Failed(
        string ErrorCode,
        string Diagnostic,
        StyleVisionFailureKind Kind = StyleVisionFailureKind.Internal,
        int? StatusCode = null) : StyleVisionAnalyzerResult;
}

/// <summary>Доменные категориальные признаки после применения application-политики confidence.</summary>
/// <param name="Captions">Расположение субтитров.</param>
/// <param name="Palette">Характер палитры.</param>
/// <param name="Transition">Преобладающий переход.</param>
/// <param name="VisualHook">Архетип первого кадра.</param>
/// <param name="CaptionAppearance">Оформление после confidence-проверки либо <see langword="null"/>.</param>
public sealed record StyleVisionAnalysis(
    StyleCategory<CaptionLayout> Captions,
    StyleCategory<PaletteStyle> Palette,
    StyleCategory<TransitionKind> Transition,
    StyleCategory<VisualHookKind> VisualHook,
    CaptionAppearance? CaptionAppearance = null);

/// <summary>Состояние достоверности vision cost ledger.</summary>
public enum StyleVisionCostLedgerState
{
    /// <summary>Все исходы и стоимости известны.</summary>
    Known,
    /// <summary>Хотя бы один исход или стоимость неизвестны.</summary>
    Unknown,
    /// <summary>Ledger содержит некорректные данные.</summary>
    Invalid
}

/// <summary>Сводка платных vision-попыток intake-сессии.</summary>
/// <param name="State">Достоверность ledger.</param>
/// <param name="ActualCostUsd">Сумма в долларах США или <see langword="null" /> при неизвестной стоимости.</param>
/// <param name="HasCompletedAttempt">Признак завершённого intent.</param>
public sealed record StyleVisionCostLedger(
    StyleVisionCostLedgerState State,
    decimal? ActualCostUsd,
    bool HasCompletedAttempt);

/// <summary>Сохранённая попытка платного vision-вызова.</summary>
/// <param name="AttemptId">Идентификатор попытки.</param>
/// <param name="IntakeSessionId">Идентификатор intake-сессии.</param>
/// <param name="AttemptKey">Уникальный ключ intent; <see langword="null" /> недопустим.</param>
/// <param name="EstimatedCostUsd">Оценка стоимости в долларах США.</param>
/// <param name="PromptTokens">Входные токены или <see langword="null" />, если неизвестны.</param>
/// <param name="PromptCacheHitTokens">Кэшированные входные токены или <see langword="null" />.</param>
/// <param name="PromptCacheMissTokens">Некэшированные входные токены или <see langword="null" />.</param>
/// <param name="CompletionTokens">Выходные токены или <see langword="null" />.</param>
/// <param name="ActualCostUsd">Фактическая стоимость или <see langword="null" />, если неизвестна.</param>
/// <param name="Status">Стабильный статус; <see langword="null" /> недопустим.</param>
/// <param name="ErrorCode">Безопасный код или <see langword="null" /> при успехе/старте.</param>
/// <param name="SafeDiagnostic">Безопасная диагностика или <see langword="null" />.</param>
/// <param name="Provider">Имя провайдера; <see langword="null" /> недопустимо.</param>
/// <param name="Model">Имя модели; <see langword="null" /> недопустимо.</param>
/// <param name="StartedAt">Время начала.</param>
/// <param name="CompletedAt">Время завершения или <see langword="null" /> для started.</param>
/// <param name="Analysis">Проверенный результат или <see langword="null" />, если попытка не завершилась успешно.</param>
public sealed record StyleVisionAttemptRecord(
    Guid AttemptId,
    Guid IntakeSessionId,
    string AttemptKey,
    decimal EstimatedCostUsd,
    int? PromptTokens,
    int? PromptCacheHitTokens,
    int? PromptCacheMissTokens,
    int? CompletionTokens,
    decimal? ActualCostUsd,
    string Status,
    string? ErrorCode,
    string? SafeDiagnostic,
    string Provider,
    string Model,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    StyleVisionAnalysis? Analysis = null);

/// <summary>Хранилище ledger платных vision-попыток.</summary>
public interface IStyleVisionAttemptStore
{
    /// <summary>Возвращает ledger указанной intake-сессии.</summary>
    /// <param name="intakeSessionId">Идентификатор intake-сессии.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сводка сохранённых платных попыток; <see langword="null" /> не возвращается.</returns>
    Task<StyleVisionCostLedger> GetLedgerAsync(Guid intakeSessionId, CancellationToken cancellationToken);
    /// <summary>Идемпотентно сохраняет начало или завершение попытки.</summary>
    /// <param name="attempt">Сохраняемая попытка; <see langword="null" /> недопустима.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task SaveAsync(StyleVisionAttemptRecord attempt, CancellationToken cancellationToken);

    /// <summary>Возвращает сохранённый успешный результат или <see langword="null" />.</summary>
    /// <param name="intakeSessionId">Идентификатор intake-сессии.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task<StyleVisionAttemptRecord?> FindSucceededAsync(
        Guid intakeSessionId,
        CancellationToken cancellationToken) => Task.FromResult<StyleVisionAttemptRecord?>(null);
}

/// <summary>Состояние подтверждения стоимости vision-вызова.</summary>
public enum StyleVisionApprovalStatus
{
    /// <summary>Решение ещё не принято.</summary>
    Pending,
    /// <summary>Стоимость подтверждена.</summary>
    Approved,
    /// <summary>Стоимость отклонена.</summary>
    Rejected
}

/// <summary>Решение владельца по стоимости vision-вызова.</summary>
public enum StyleVisionApprovalDecision
{
    /// <summary>Подтвердить стоимость.</summary>
    Approve,
    /// <summary>Отклонить стоимость.</summary>
    Reject
}

/// <summary>Сохранённый точный snapshot подтверждения стоимости.</summary>
/// <param name="ApprovalId">Идентификатор подтверждения.</param>
/// <param name="IntakeSessionId">Идентификатор intake-сессии.</param>
/// <param name="TelegramUserId">Идентификатор владельца.</param>
/// <param name="Version">Монотонная версия.</param>
/// <param name="EstimatedCostUsd">Оценка стоимости в долларах США.</param>
/// <param name="AccumulatedActualCostUsd">Накопленная стоимость в долларах США.</param>
/// <param name="LimitUsd">Лимит в долларах США.</param>
/// <param name="Status">Состояние решения.</param>
/// <param name="CreatedAt">Время создания.</param>
/// <param name="DecidedAt">Время решения или <see langword="null" /> для pending.</param>
public sealed record StyleVisionApproval(
    Guid ApprovalId,
    Guid IntakeSessionId,
    long TelegramUserId,
    int Version,
    decimal EstimatedCostUsd,
    decimal AccumulatedActualCostUsd,
    decimal LimitUsd,
    StyleVisionApprovalStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt);

/// <summary>Хранилище подтверждений стоимости vision-вызова.</summary>
public interface IStyleVisionApprovalStore
{
    /// <summary>Возвращает последнюю версию подтверждения либо <see langword="null" />.</summary>
    /// <param name="intakeSessionId">Идентификатор intake-сессии.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken);
    /// <summary>Сохраняет pending snapshot или возвращает существующий pending snapshot.</summary>
    /// <param name="intakeSessionId">Идентификатор intake-сессии.</param>
    /// <param name="telegramUserId">Идентификатор владельца Telegram.</param>
    /// <param name="estimatedCostUsd">Оценка стоимости в долларах США.</param>
    /// <param name="accumulatedActualCostUsd">Уже накопленная стоимость в долларах США.</param>
    /// <param name="limitUsd">Лимит без подтверждения в долларах США.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сохранённый точный snapshot; <see langword="null" /> не возвращается.</returns>
    Task<StyleVisionApproval> SavePendingAsync(
        Guid intakeSessionId,
        long telegramUserId,
        decimal estimatedCostUsd,
        decimal accumulatedActualCostUsd,
        decimal limitUsd,
        CancellationToken cancellationToken);
    /// <summary>Атомарно применяет решение владельца к указанной версии.</summary>
    /// <param name="intakeSessionId">Идентификатор intake-сессии.</param>
    /// <param name="telegramUserId">Идентификатор владельца Telegram.</param>
    /// <param name="version">Версия snapshot.</param>
    /// <param name="decision">Решение владельца.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true" />, если решение применено впервые.</returns>
    Task<bool> ResolveAsync(
        Guid intakeSessionId,
        long telegramUserId,
        int version,
        StyleVisionApprovalDecision decision,
        CancellationToken cancellationToken);
}

/// <summary>Оркестрирует оценку, approval, аудит стоимости и application mapping.</summary>
public sealed class StyleVisionAnalyzer
{
    private readonly IStyleVisionProvider provider;
    private readonly IStyleVisionAttemptStore attemptStore;
    private readonly IStyleVisionApprovalStore approvalStore;

    /// <summary>Создаёт application service.</summary>
    /// <param name="provider">Провайдер visual-классификации; <see langword="null" /> недопустим.</param>
    /// <param name="attemptStore">Хранилище платных попыток; <see langword="null" /> недопустимо.</param>
    /// <param name="approvalStore">Хранилище подтверждений; <see langword="null" /> недопустимо.</param>
    public StyleVisionAnalyzer(IStyleVisionProvider provider, IStyleVisionAttemptStore attemptStore, IStyleVisionApprovalStore approvalStore)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.attemptStore = attemptStore ?? throw new ArgumentNullException(nameof(attemptStore));
        this.approvalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
    }

    /// <summary>Выполняет не более одного платного вызова для intake intent.</summary>
    /// <param name="request">Проверяемый запрос; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    /// <returns>Типизированный успешный, ожидающий подтверждения или ошибочный результат.</returns>
    public async Task<StyleVisionAnalyzerResult> ExecuteAsync(StyleVisionAnalyzerRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.CostLimitUsd < 0m || request.ConfidenceThresholdFraction is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(request));

        StyleVisionCostLedger ledger = await attemptStore.GetLedgerAsync(request.IntakeSessionId, cancellationToken);
        if (ledger.State != StyleVisionCostLedgerState.Known || ledger.ActualCostUsd is not decimal accumulated)
            return new StyleVisionAnalyzerResult.Failed("style_vision.cost_unknown", "The stored style vision cost ledger does not permit an automatic provider retry.");
        if (ledger.HasCompletedAttempt)
        {
            StyleVisionAttemptRecord? completed = await attemptStore.FindSucceededAsync(
                request.IntakeSessionId, cancellationToken);
            if (completed?.Analysis is not null && completed.ActualCostUsd is decimal actualCost)
            {
                return new StyleVisionAnalyzerResult.Succeeded(
                    completed.Analysis,
                    new StyleVisionUsage(
                        completed.PromptTokens ?? 0,
                        completed.PromptCacheHitTokens ?? 0,
                        completed.PromptCacheMissTokens ?? 0,
                        completed.CompletionTokens ?? 0,
                        actualCost),
                    completed.Provider,
                    completed.Model);
            }
            return new StyleVisionAnalyzerResult.Failed("style_vision.attempt_already_completed", "The style vision provider intent has already completed.");
        }

        StyleVisionCostEstimate estimate = await provider.EstimateCostAsync(request.VisionRequest, cancellationToken);
        StyleVisionApproval? approval = await approvalStore.FindAsync(request.IntakeSessionId, cancellationToken);
        bool approved = approval is { Status: StyleVisionApprovalStatus.Approved }
            && approval.TelegramUserId == request.TelegramUserId
            && approval.EstimatedCostUsd == estimate.EstimatedCostUsd
            && approval.AccumulatedActualCostUsd == accumulated
            && approval.LimitUsd == request.CostLimitUsd;
        bool rejected = approval is { Status: StyleVisionApprovalStatus.Rejected }
            && approval.TelegramUserId == request.TelegramUserId
            && approval.EstimatedCostUsd == estimate.EstimatedCostUsd
            && approval.AccumulatedActualCostUsd == accumulated
            && approval.LimitUsd == request.CostLimitUsd;
        if (rejected)
            return new StyleVisionAnalyzerResult.Failed(
                "style_vision.cost_rejected",
                "The user rejected the style vision cost estimate.");
        if (accumulated + estimate.EstimatedCostUsd > request.CostLimitUsd && !approved)
        {
            StyleVisionApproval pending = await approvalStore.SavePendingAsync(
                request.IntakeSessionId, request.TelegramUserId, estimate.EstimatedCostUsd,
                accumulated, request.CostLimitUsd, cancellationToken);
            return new StyleVisionAnalyzerResult.CostApprovalRequired(estimate, accumulated, request.CostLimitUsd, pending.Version);
        }

        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        StyleVisionAttemptRecord attempt = new(
            Guid.NewGuid(), request.IntakeSessionId, $"{request.IntakeSessionId:N}:analysis",
            estimate.EstimatedCostUsd, null, null, null, null, null, "started", null, null,
            estimate.Provider, estimate.Model, startedAt, null);
        await attemptStore.SaveAsync(attempt, cancellationToken);

        StyleVisionResult providerResult;
        try
        {
            providerResult = await provider.AnalyzeAsync(request.VisionRequest, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await attemptStore.SaveAsync(
                Complete(attempt, null, "style_vision.caller_cancelled", "The caller cancelled the style vision request."),
                CancellationToken.None);
            throw;
        }

        if (providerResult is StyleVisionResult.Succeeded succeeded)
        {
            StyleVisionProviderAnalysis source = succeeded.Analysis;
            StyleVisionAnalysis analysis = new(
                MapCategory<CaptionLayout>(source.Captions, request.ConfidenceThresholdFraction),
                MapCategory<PaletteStyle>(source.Palette, request.ConfidenceThresholdFraction),
                MapCategory<TransitionKind>(source.Transition, request.ConfidenceThresholdFraction),
                MapCategory<VisualHookKind>(source.VisualHook, request.ConfidenceThresholdFraction),
                source.CaptionAppearance is { } appearance && appearance.ConfidenceFraction >= request.ConfidenceThresholdFraction
                    ? appearance : null);
            await attemptStore.SaveAsync(
                Complete(attempt, succeeded.Usage, null, null, "succeeded") with { Analysis = analysis },
                CancellationToken.None);
            return new StyleVisionAnalyzerResult.Succeeded(
                analysis, succeeded.Usage, estimate.Provider, estimate.Model);
        }

        (string code, string diagnostic, StyleVisionUsage? usage, StyleVisionFailureKind kind, int? statusCode) = providerResult switch
        {
            StyleVisionResult.MalformedResponse value =>
                (value.ErrorCode, value.Diagnostic, value.Usage, StyleVisionFailureKind.MalformedResponse, null),
            StyleVisionResult.Refused value =>
                (value.ErrorCode, value.Diagnostic, value.Usage, StyleVisionFailureKind.Refused, null),
            StyleVisionResult.TransientFailure value =>
                (value.ErrorCode, value.Diagnostic, value.Usage, StyleVisionFailureKind.Transient, value.StatusCode),
            StyleVisionResult.TimedOut value =>
                (value.ErrorCode, value.Diagnostic, value.Usage, StyleVisionFailureKind.TimedOut, null),
            StyleVisionResult.PermanentFailure value =>
                (value.ErrorCode, value.Diagnostic, value.Usage, StyleVisionFailureKind.Permanent, value.StatusCode),
            _ => ("style_vision.provider_failure", "The style vision provider returned an unsupported result.",
                null, StyleVisionFailureKind.Internal, null)
        };
        await attemptStore.SaveAsync(Complete(attempt, usage, code, diagnostic), CancellationToken.None);
        return new StyleVisionAnalyzerResult.Failed(code, diagnostic, kind, statusCode);
    }

    private static StyleVisionAttemptRecord Complete(
        StyleVisionAttemptRecord attempt,
        StyleVisionUsage? usage,
        string? errorCode,
        string? diagnostic,
        string status = "failed") => attempt with
        {
            PromptTokens = usage?.PromptTokens,
            PromptCacheHitTokens = usage?.PromptCacheHitTokens,
            PromptCacheMissTokens = usage?.PromptCacheMissTokens,
            CompletionTokens = usage?.CompletionTokens,
            ActualCostUsd = usage?.ActualCostUsd,
            Status = status,
            ErrorCode = errorCode,
            SafeDiagnostic = diagnostic,
            CompletedAt = DateTimeOffset.UtcNow
        };

    private static StyleCategory<TCategory> MapCategory<TCategory>(
        StyleVisionProviderCategory category,
        decimal confidenceThresholdFraction)
        where TCategory : struct, Enum
    {
        TCategory value = category.ConfidenceFraction < confidenceThresholdFraction
            ? Enum.Parse<TCategory>("Unknown", ignoreCase: false)
            : Enum.Parse<TCategory>(category.Value, ignoreCase: false);
        return new StyleCategory<TCategory>(value, category.ConfidenceFraction);
    }
}
