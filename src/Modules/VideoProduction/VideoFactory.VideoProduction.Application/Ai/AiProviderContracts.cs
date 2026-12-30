using System.Collections.Immutable;

namespace VideoFactory.VideoProduction.Application.Ai;

/// <summary>Способ учёта вызова; подписочная квота не является денежной ценой API.</summary>
public enum AiBillingKind
{
    /// <summary>API с отдельной оплатой.</summary>
    MeteredApi,
    /// <summary>Авторизованное использование плана ChatGPT.</summary>
    ChatGptPlan
}

/// <summary>Проверенное изображение для модели; секреты и произвольные пути не передаются.</summary>
/// <param name="Id">Стабильный идентификатор кадра; null недопустим.</param>
/// <param name="JpegBytes">Проверенный JPEG.</param>
/// <param name="Sha256">SHA-256 байтов; null недопустим.</param>
public sealed record AiImage(string Id, ReadOnlyMemory<byte> JpegBytes, string Sha256);

/// <summary>Нейтральный запрос с раздельными доверенными инструкциями и недоверенными данными.</summary>
/// <param name="OperationKey">Идентичность операции и контекста владельца; null недопустим.</param>
/// <param name="Instructions">Доверенные инструкции приложения; null недопустим.</param>
/// <param name="Input">Недоверенные данные источников; null недопустим.</param>
/// <param name="OutputSchema">Закрытая JSON Schema ответа; null недопустим.</param>
/// <param name="Images">Ограниченный набор изображений, может быть пустым.</param>
/// <param name="MaximumOutputTokens">Лимит выходных токенов.</param>
/// <param name="RemainingBudgetUsd">Оставшийся разрешённый денежный бюджет API в USD.</param>
public sealed record AiRequest(string OperationKey, string Instructions, string Input, string OutputSchema,
    ImmutableArray<AiImage> Images, int MaximumOutputTokens, decimal RemainingBudgetUsd);

/// <summary>Закреплённый выбор провайдера и модели.</summary>
/// <param name="Provider">Идентификатор зарегистрированного адаптера; null недопустим.</param>
/// <param name="Model">Явно выбранная модель; null недопустим.</param>
public sealed record AiProviderSelection(string Provider, string Model);

/// <summary>Разрешённый маршрут вызова без неявного перехода к платному сервису.</summary>
/// <param name="Primary">Основной выбор; null недопустим.</param>
/// <param name="Fallback">Резервный выбор; null означает отсутствие резерва.</param>
/// <param name="AllowPaidFallback">Явное разрешение платного резервного вызова.</param>
public sealed record AiRoute(AiProviderSelection Primary, AiProviderSelection? Fallback = null, bool AllowPaidFallback = false);

/// <summary>Измеренное потребление; null в числовых полях означает отсутствие подтверждённых сведений.</summary>
/// <param name="Billing">Способ учёта.</param>
/// <param name="InputTokens">Известное число входных токенов или null.</param>
/// <param name="OutputTokens">Известное число выходных токенов или null.</param>
/// <param name="ActualCostUsd">Подтверждённая стоимость API в USD или null; квота подписки не пересчитывается по тарифам API.</param>
public sealed record AiUsage(AiBillingKind Billing, long? InputTokens, long? OutputTokens, decimal? ActualCostUsd);

/// <summary>Классификация ожидаемого отказа внешней модели.</summary>
public enum AiFailureKind
{
    /// <summary>Адаптер либо необходимая возможность отсутствует.</summary>
    Unavailable,
    /// <summary>Требуется авторизация владельца.</summary>
    AuthenticationRequired,
    /// <summary>Исчерпана квота; немедленный повтор запрещён.</summary>
    QuotaExceeded,
    /// <summary>Подтверждённый временный отказ до обработки запроса.</summary>
    Retryable,
    /// <summary>Ответ не прошёл валидацию.</summary>
    InvalidResponse,
    /// <summary>Постоянный отказ.</summary>
    Permanent,
    /// <summary>Запрос мог выполниться; автоматический повтор запрещён.</summary>
    UnknownOutcome,
    /// <summary>Отмена вызывающей стороны.</summary>
    Cancelled,
    /// <summary>Необходимо отдельное разрешение дополнительных расходов.</summary>
    CostApprovalRequired
}

/// <summary>Безопасная диагностика ожидаемого отказа.</summary>
/// <param name="Kind">Классификация.</param>
/// <param name="Code">Исходный или стабильный адаптерский код; null недопустим.</param>
/// <param name="Message">Диагностика без секретов и содержимого ответа; null недопустим.</param>
/// <param name="RetryAtUtc">Подтверждённое время возможного продолжения или null, если неизвестно.</param>
public sealed record AiFailure(AiFailureKind Kind, string Code, string Message, DateTimeOffset? RetryAtUtc = null);

/// <summary>Итог вызова; при успехе Json не null и Failure равен null.</summary>
/// <param name="Json">Финальный JSON либо null при отказе.</param>
/// <param name="Usage">Подтверждённое потребление либо null.</param>
/// <param name="Failure">Отказ либо null при успехе.</param>
/// <param name="Operation">Ссылка на сохранённую попытку, назначенная исполнителем; null у ответа адаптера.</param>
public sealed record AiReply(string? Json, AiUsage? Usage, AiFailure? Failure, AiOperationReference? Operation = null)
{
    /// <summary>Признак полученного успешного ответа, ещё требующего прикладной валидации.</summary>
    public bool IsSuccess => Json is not null && Failure is null;
}

/// <summary>Идентифицирует конкретную сохранённую попытку для ожидания и подтверждения авторизации.</summary>
/// <param name="Key">Ключ операции; null недопустим.</param>
/// <param name="AttemptNumber">Номер попытки, начиная с 1.</param>
public sealed record AiOperationReference(string Key, int AttemptNumber);

/// <summary>Единая граница внешнего AI-провайдера; доменные правила и очередь находятся в C# application.</summary>
public interface IAiProvider
{
    /// <summary>Идентификатор адаптера; null недопустим.</summary>
    string Id { get; }
    /// <summary>Способ оплаты или использования квоты.</summary>
    AiBillingKind Billing { get; }
    /// <summary>Поддерживает ли адаптер изображения.</summary>
    bool SupportsImages { get; }
    /// <summary>Консервативная стоимость API без выполнения запроса; null допустим для подписки.</summary>
    Task<decimal?> EstimateCostAsync(AiRequest request, string model, CancellationToken cancellationToken);
    /// <summary>Выполняет один вызов с отменой и возвращает типизированный итог; null недопустим.</summary>
    Task<AiReply> ExecuteAsync(AiRequest request, string model, CancellationToken cancellationToken);
}

/// <summary>Состояние intent/result внешней операции.</summary>
public enum AiOperationStatus
{
    /// <summary>Вызов начат, но его завершение не подтверждено.</summary>
    Started,
    /// <summary>Итог сохранён.</summary>
    Completed
}

/// <summary>Сохранённая операция; Reply равен null только до подтверждения результата.</summary>
/// <param name="Key">Ключ операции; null недопустим.</param>
/// <param name="Status">Состояние попытки.</param>
/// <param name="Reply">Подтверждённый итог или null до завершения.</param>
/// <param name="AttemptNumber">Номер попытки, начиная с 1.</param>
public sealed record AiOperation(string Key, AiOperationStatus Status, AiReply? Reply, int AttemptNumber = 1);

/// <summary>Атомарная регистрация операции и сохранение проверенного результата.</summary>
public interface IAiOperationStore
{
    /// <summary>Возвращает существующую операцию или null, если новый intent создан текущим вызовом.</summary>
    Task<AiOperation?> TryBeginAsync(string key, CancellationToken cancellationToken);
    /// <summary>Сохраняет итог зарегистрированной операции; аргументы не допускают null.</summary>
    Task CompleteAsync(string key, AiReply reply, CancellationToken cancellationToken);

    /// <summary>Завершает только указанную попытку; запоздавший результат не заменяет сохранённый.</summary>
    Task CompleteAttemptAsync(string key, int attemptNumber, AiReply reply, CancellationToken cancellationToken);

    /// <summary>Атомарно начинает следующую попытку после разрешённого ожидания. false означает отсутствие разрешения либо проигранную гонку.</summary>
    Task<bool> TryResumeAsync(string key, int expectedAttemptNumber, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Подтверждает восстановление авторизации для конкретной последней попытки. Вызывается только доверенным обработчиком после проверки доступа; токены не передаются.</summary>
    Task<bool> ConfirmAuthenticationAsync(string key, int expectedAttemptNumber, CancellationToken cancellationToken);

    /// <summary>Читает историю по возрастанию номера; неизвестный ключ даёт пустой список, null недопустим.</summary>
    Task<IReadOnlyList<AiOperation>> GetHistoryAsync(string key, CancellationToken cancellationToken);
}
