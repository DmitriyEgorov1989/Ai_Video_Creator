using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;

namespace VideoFactory.VideoProduction.Application.Jobs.State;

/// <summary>
/// Определяет persistence seam для восстановления и конкурентного перехода состояния Job.
/// </summary>
public interface IJobStateStore
{
    /// <summary>
    /// Возвращает сохранённое состояние Job или <see langword="null"/>, если Job не найден.
    /// </summary>
    /// <param name="jobId">Идентификатор Job.</param>
    /// <param name="cancellationToken">Токен отмены операции.</param>
    /// <returns>Сохранённая запись или <see langword="null"/>.</returns>
    Task<JobCreationRecord?> GetAsync(JobId jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Применяет переход только при совпадении ожидаемых статуса и этапа.
    /// </summary>
    /// <param name="jobId">Идентификатор Job.</param>
    /// <param name="expectedStatus">Ожидаемый текущий статус.</param>
    /// <param name="expectedStage">Ожидаемый текущий этап.</param>
    /// <param name="nextProgress">Новое состояние Job.</param>
    /// <param name="cancellationToken">Токен отмены операции.</param>
    /// <returns>Применённый переход, конфликт или отсутствие Job.</returns>
    Task<JobStateTransitionResult> TryTransitionAsync(
        JobId jobId,
        JobStatus expectedStatus,
        ProductionStage expectedStage,
        JobProgress nextProgress,
        CancellationToken cancellationToken);

    /// <summary>Атомарно возобновляет Failed/Rendering или Failed/Critique для ожидаемых Variant, плана и последней попытки этапа.</summary>
    /// <param name="jobId">Идентификатор Job.</param>
    /// <param name="variantId">Ожидаемый активный Variant.</param>
    /// <param name="revisionId">Ожидаемая утверждённая ревизия.</param>
    /// <param name="failedAttemptId">Последняя завершённая неудачная попытка выбранного этапа.</param>
    /// <param name="nextProgress">Проверенное доменом Running/Rendering или Running/Critique; не <see langword="null"/>.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Применённый переход, конфликт или отсутствие Job; реализация по умолчанию не изменяет состояние.</returns>
    async Task<JobStateTransitionResult> TryResumeRenderingAsync(JobId jobId, VariantId variantId,
        RevisionId revisionId, Guid failedAttemptId, JobProgress nextProgress, CancellationToken cancellationToken)
    {
        JobCreationRecord? current = await GetAsync(jobId, cancellationToken);
        return current is null ? new JobStateTransitionResult.NotFound() : new JobStateTransitionResult.Conflict(current);
    }
}
