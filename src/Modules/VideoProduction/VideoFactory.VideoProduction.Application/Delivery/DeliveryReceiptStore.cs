using VideoFactory.VideoProduction.Domain.Identifiers;

namespace VideoFactory.VideoProduction.Application.Delivery;

/// <summary>Неизменяемая запись попытки доставки.</summary>
/// <param name="ReceiptId">Идентификатор попытки.</param>
/// <param name="JobId">Идентификатор задания.</param>
/// <param name="VariantId">Идентификатор варианта.</param>
/// <param name="ArtifactId">Идентификатор отправленного final artifact.</param>
/// <param name="RecipientId">Идентификатор получателя.</param>
/// <param name="RemoteMessageId">Идентификатор сообщения провайдера или <see langword="null"/>.</param>
/// <param name="Status">Статус попытки.</param>
/// <param name="ErrorCode">Код ошибки или <see langword="null"/>.</param>
/// <param name="ErrorMessage">Сообщение ошибки или <see langword="null"/>.</param>
/// <param name="UploadedSha256">SHA-256 прочитанного upload-потока или <see langword="null"/> для старой или неуспешной попытки.</param>
/// <param name="UploadedSizeBytes">Размер прочитанного upload-потока или <see langword="null"/> для старой или неуспешной попытки.</param>
public sealed record DeliveryReceipt(
    Guid ReceiptId,
    JobId JobId,
    VariantId VariantId,
    ArtifactId ArtifactId,
    long RecipientId,
    string? RemoteMessageId,
    string Status,
    string? ErrorCode,
    string? ErrorMessage,
    string? UploadedSha256 = null,
    long? UploadedSizeBytes = null);

/// <summary>Намерение отправить конкретный итоговый артефакт получателю.</summary>
/// <param name="ReceiptId">Стабильный идентификатор попытки, используемый при её завершении.</param>
/// <param name="JobId">Идентификатор задания.</param>
/// <param name="VariantId">Идентификатор варианта.</param>
/// <param name="ArtifactId">Идентификатор итогового артефакта.</param>
/// <param name="RecipientId">Идентификатор получателя.</param>
/// <param name="ExpectedSha256">Ожидаемый SHA-256 итогового артефакта.</param>
/// <param name="ExpectedSizeBytes">Ожидаемый размер итогового артефакта в байтах.</param>
public sealed record DeliveryIntent(
    Guid ReceiptId,
    JobId JobId,
    VariantId VariantId,
    ArtifactId ArtifactId,
    long RecipientId,
    string ExpectedSha256,
    long ExpectedSizeBytes);

/// <summary>Ручное решение владельца для доставки с неизвестным результатом.</summary>
public enum DeliveryReconciliationResolution
{
    /// <summary>Владелец подтвердил доставку и предоставил проверяемые данные upload.</summary>
    Confirmed,

    /// <summary>Владелец подтвердил отсутствие доставки; следующая попытка может быть начата отдельно.</summary>
    Failed
}

/// <summary>Ручное решение по незавершённому delivery intent.</summary>
/// <param name="ReceiptId">Идентификатор intent со статусом <c>sending</c>.</param>
/// <param name="Resolution">Подтверждённый владельцем результат.</param>
/// <param name="RemoteMessageId">Идентификатор сообщения при подтверждении или <see langword="null"/> при отсутствии доставки.</param>
/// <param name="UploadedSha256">Проверенный SHA-256 upload при подтверждении или <see langword="null"/> при отсутствии доставки.</param>
/// <param name="UploadedSizeBytes">Проверенный размер upload в байтах при подтверждении или <see langword="null"/> при отсутствии доставки.</param>
/// <param name="Reason">Непустое безопасное обоснование ручного решения без секретов и пользовательского содержимого.</param>
public sealed record DeliveryReconciliation(
    Guid ReceiptId,
    DeliveryReconciliationResolution Resolution,
    string? RemoteMessageId,
    string? UploadedSha256,
    long? UploadedSizeBytes,
    string Reason);

/// <summary>Результат ручного согласования delivery intent.</summary>
public enum DeliveryReconciliationResult
{
    /// <summary>Решение сохранено.</summary>
    Reconciled,

    /// <summary>Receipt не найден.</summary>
    NotFound,

    /// <summary>Receipt уже вышел из состояния <c>sending</c>.</summary>
    AlreadyReconciled,

    /// <summary>Решение не содержит согласованных проверяемых данных.</summary>
    InvalidEvidence
}

/// <summary>Результат восстановления или регистрации намерения доставки.</summary>
public abstract record DeliveryIntentStart
{
    /// <summary>Новое намерение сохранено, отправку можно начинать.</summary>
    public sealed record Started : DeliveryIntentStart;

    /// <summary>Доставка уже имеет надёжный успешный barrier.</summary>
    public sealed record AlreadySucceeded : DeliveryIntentStart;

    /// <summary>Сохранено намерение без достоверного результата; автоматическая повторная отправка запрещена.</summary>
    public sealed record DeliveryUncertain : DeliveryIntentStart;
}

/// <summary>Сохраняет результат каждой попытки доставки.</summary>
public interface IDeliveryReceiptStore
{
    /// <summary>Возвращает последнюю успешную receipt V2 для точной идентичности доставки.</summary>
    /// <param name="jobId">Идентификатор Job.</param>
    /// <param name="variantId">Идентификатор Variant.</param>
    /// <param name="artifactId">Идентификатор final MP4.</param>
    /// <param name="recipientId">Идентификатор владельца-получателя.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Receipt или <see langword="null"/>, если проверяемое подтверждение отсутствует; legacy V1 не подходит.</returns>
    Task<DeliveryReceipt?> FindConfirmedAsync(JobId jobId, VariantId variantId, ArtifactId artifactId,
        long recipientId, CancellationToken cancellationToken) => Task.FromResult<DeliveryReceipt?>(null);

    /// <summary>Атомарно проверяет recovery-state и сохраняет новое намерение до внешней отправки.</summary>
    /// <param name="intent">Намерение и актуальная идентичность итогового артефакта.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Разрешение начать отправку либо восстановленное состояние.</returns>
    Task<DeliveryIntentStart> TryStartAsync(DeliveryIntent intent, CancellationToken cancellationToken);

    /// <summary>Атомарно начинает явно запрошенную повторную доставку, игнорируя прошлый success, но блокируя незавершённый intent.</summary>
    /// <param name="intent">Намерение повторной доставки.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><c>Started</c> либо <c>DeliveryUncertain</c>; автоматическая отправка при uncertainty запрещена.</returns>
    Task<DeliveryIntentStart> TryStartRepeatAsync(DeliveryIntent intent, CancellationToken cancellationToken);

    /// <summary>Идемпотентно завершает ранее сохранённое намерение результатом попытки.</summary>
    /// <param name="receipt">Итоговая запись с тем же идентификатором, что у намерения.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task CompleteAsync(DeliveryReceipt receipt, CancellationToken cancellationToken);

    /// <summary>Атомарно применяет явное ручное решение к intent с неизвестным результатом.</summary>
    /// <param name="reconciliation">Решение владельца и проверяемые данные подтверждённой доставки.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Ожидаемый результат без автоматической повторной отправки.</returns>
    Task<DeliveryReconciliationResult> ReconcileAsync(
        DeliveryReconciliation reconciliation,
        CancellationToken cancellationToken);

    /// <summary>Сохраняет результат одной попытки доставки.</summary>
    /// <param name="receipt">Неизменяемая запись попытки.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    Task AppendAsync(DeliveryReceipt receipt, CancellationToken cancellationToken);

    /// <summary>Проверяет, была ли уже подтверждена доставка этого артефакта получателю.</summary>
    /// <param name="jobId">Идентификатор задания.</param>
    /// <param name="variantId">Идентификатор варианта.</param>
    /// <param name="artifactId">Идентификатор доставляемого final artifact.</param>
    /// <param name="recipientId">Идентификатор получателя.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true"/>, если успешная доставка уже сохранена.</returns>
    Task<bool> HasSucceededAsync(
        JobId jobId,
        VariantId variantId,
        ArtifactId artifactId,
        long recipientId,
        CancellationToken cancellationToken);

    /// <summary>Проверяет наличие незавершённого intent, запрещающего автоматическую или повторную отправку.</summary>
    /// <param name="jobId">Идентификатор задания.</param>
    /// <param name="variantId">Идентификатор варианта.</param>
    /// <param name="artifactId">Идентификатор final artifact.</param>
    /// <param name="recipientId">Идентификатор получателя.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns><see langword="true" />, если результат предыдущей отправки неизвестен.</returns>
    Task<bool> HasUncertainAsync(
        JobId jobId,
        VariantId variantId,
        ArtifactId artifactId,
        long recipientId,
        CancellationToken cancellationToken);
}
