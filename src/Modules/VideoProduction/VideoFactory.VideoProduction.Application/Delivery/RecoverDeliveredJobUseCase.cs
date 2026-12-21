using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using System.Security.Cryptography;

namespace VideoFactory.VideoProduction.Application.Delivery;

/// <summary>Итог отдельной операции восстановления уже доставленного Job.</summary>
public enum DeliveryRecoveryStatus
{
    /// <summary>Подтверждённый Job переведён в Completed.</summary>
    Completed,
    /// <summary>Проверенный Job уже завершён; повторное изменение не требуется.</summary>
    AlreadyCompleted,
    /// <summary>Подтверждения недостаточно, состояние не изменено.</summary>
    Rejected
}

/// <summary>Результат восстановления без повторного сетевого действия.</summary>
/// <param name="Status">Итог операции.</param>
/// <param name="ErrorCode">Код отказа или <see langword="null"/> при успехе.</param>
/// <param name="ErrorMessage">Безопасная диагностика или <see langword="null"/> при успехе.</param>
public sealed record DeliveryRecoveryResult(DeliveryRecoveryStatus Status, string? ErrorCode, string? ErrorMessage);

/// <summary>Проверяет существующую доставку перед восстановлением Job; отправку файла не выполняет.</summary>
public sealed class RecoverDeliveredJobUseCase
{
    private readonly IJobStateStore stateStore;
    private readonly IRepeatDeliveryArtifactSource artifactSource;
    private readonly IDeliveryReceiptStore receiptStore;

    /// <summary>Создаёт операцию на существующих seams состояния, проверенного артефакта и receipt.</summary>
    /// <param name="stateStore">Хранилище Job; не <see langword="null"/>.</param>
    /// <param name="artifactSource">Источник проверенного final; не <see langword="null"/>.</param>
    /// <param name="receiptStore">Хранилище подтверждений; не <see langword="null"/>.</param>
    public RecoverDeliveredJobUseCase(IJobStateStore stateStore, IRepeatDeliveryArtifactSource artifactSource,
        IDeliveryReceiptStore receiptStore)
    {
        this.stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        this.artifactSource = artifactSource ?? throw new ArgumentNullException(nameof(artifactSource));
        this.receiptStore = receiptStore ?? throw new ArgumentNullException(nameof(receiptStore));
    }

    /// <summary>Проверяет данные для явного восстановления Job без render, AI и Telegram-вызовов.</summary>
    /// <param name="jobId">Идентификатор восстанавливаемого Job.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Проверяемый результат; <see langword="null"/> не возвращается.</returns>
    public async Task<DeliveryRecoveryResult> ExecuteAsync(JobId jobId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        JobCreationRecord? job = await stateStore.GetAsync(jobId, cancellationToken);
        if (job?.TelegramUserId is not long owner || owner <= 0)
            return new(DeliveryRecoveryStatus.Rejected, "delivery.job_missing", "The owned Job was not found.");
        if (job.Progress.Status is not (JobStatus.Failed or JobStatus.Completed) || job.Progress.Stage != ProductionStage.Delivery)
            return new(DeliveryRecoveryStatus.Rejected, "delivery.recovery_state_invalid", "Only Failed/Delivery can be recovered.");
        RepeatDeliveryArtifactResult artifact = await artifactSource.GetVerifiedAsync(job, cancellationToken);
        if (artifact is RepeatDeliveryArtifactResult.Rejected rejected)
            return new(DeliveryRecoveryStatus.Rejected, rejected.Code, rejected.Message);
        RepeatDeliveryArtifact final = ((RepeatDeliveryArtifactResult.Succeeded)artifact).Artifact;
        if (await receiptStore.HasUncertainAsync(jobId, job.VariantId, final.ArtifactId, owner, cancellationToken))
            return new(DeliveryRecoveryStatus.Rejected, "delivery.unknown_result", "An unresolved delivery intent prevents recovery.");
        DeliveryReceipt? receipt = await receiptStore.FindConfirmedAsync(jobId, job.VariantId, final.ArtifactId, owner, cancellationToken);
        if (receipt is null)
            return new(DeliveryRecoveryStatus.Rejected, "delivery.confirmation_missing", "A confirmed V2 delivery receipt is required.");
        string actualHash;
        long size;
        try
        {
            await using FileStream stream = new(final.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            size = stream.Length;
            actualHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(DeliveryRecoveryStatus.Rejected, "delivery.artifact_unavailable", exception.Message);
        }
        if (receipt.ReceiptId == Guid.Empty || receipt.JobId != jobId || receipt.VariantId != job.VariantId
            || receipt.ArtifactId != final.ArtifactId || receipt.RecipientId != owner || receipt.Status != "succeeded"
            || string.IsNullOrWhiteSpace(receipt.RemoteMessageId) || receipt.UploadedSizeBytes != size || size <= 0
            || !string.Equals(receipt.UploadedSha256, actualHash, StringComparison.OrdinalIgnoreCase))
            return new(DeliveryRecoveryStatus.Rejected, "delivery.confirmation_mismatch", "Receipt identity or uploaded bytes differ from the verified final.");
        if (job.Progress.Status == JobStatus.Completed)
            return new(DeliveryRecoveryStatus.AlreadyCompleted, null, null);
        JobStateTransitionResult transition = await stateStore.TryTransitionAsync(jobId, JobStatus.Failed,
            ProductionStage.Delivery, job.Progress.RecoverConfirmedDelivery(), cancellationToken);
        return transition is JobStateTransitionResult.Applied
            ? new(DeliveryRecoveryStatus.Completed, null, null)
            : new(DeliveryRecoveryStatus.Rejected, "delivery.recovery_conflict", "The Job changed during recovery.");
    }
}
