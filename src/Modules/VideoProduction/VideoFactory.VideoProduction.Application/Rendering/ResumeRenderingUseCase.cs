using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Stages;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;

namespace VideoFactory.VideoProduction.Application.Rendering;

/// <summary>Итог явного возобновления рендера или критики с сохранённым планом.</summary>
public enum RenderResumeStatus
{
    /// <summary>Задание возвращено к выбранному этапу.</summary>
    Resumed,
    /// <summary>Выбранный этап уже выполняется; повторный переход не требуется.</summary>
    AlreadyRunning,
    /// <summary>Запрос отклонён, состояние не изменено.</summary>
    Rejected
}

/// <summary>Результат операции без запуска процессов или внешних API.</summary>
/// <param name="Status">Результат возобновления.</param>
/// <param name="ErrorCode">Код отказа либо <see langword="null"/> при успехе.</param>
/// <param name="ErrorMessage">Диагностика отказа либо <see langword="null"/> при успехе.</param>
public sealed record RenderResumeResult(RenderResumeStatus Status, string? ErrorCode, string? ErrorMessage);

/// <summary>Возобновляет Failed/Rendering или Failed/Critique после проверки сохранённой ревизии и попытки.</summary>
public sealed class ResumeRenderingUseCase
{
    private readonly IJobStateStore states;
    private readonly IEditPlanRevisionStore plans;
    private readonly IStageAttemptStore attempts;
    private readonly ProductionStage resumeStage;

    /// <summary>Создаёт операцию на существующих хранилищах.</summary>
    /// <param name="states">Состояния заданий; не <see langword="null"/>.</param>
    /// <param name="plans">Утверждённые планы; не <see langword="null"/>.</param>
    /// <param name="attempts">История попыток; не <see langword="null"/>.</param>
    /// <param name="resumeStage">Этап Rendering или Critique, который оператор разрешает возобновить.</param>
    public ResumeRenderingUseCase(IJobStateStore states, IEditPlanRevisionStore plans, IStageAttemptStore attempts,
        ProductionStage resumeStage = ProductionStage.Rendering)
    {
        this.states = states ?? throw new ArgumentNullException(nameof(states));
        this.plans = plans ?? throw new ArgumentNullException(nameof(plans));
        this.attempts = attempts ?? throw new ArgumentNullException(nameof(attempts));
        if (resumeStage is not (ProductionStage.Rendering or ProductionStage.Critique))
            throw new ArgumentOutOfRangeException(nameof(resumeStage));
        this.resumeStage = resumeStage;
    }

    /// <summary>Возвращает задание к обработке, не меняя план и историю попыток.</summary>
    /// <param name="jobId">Идентификатор задания.</param>
    /// <param name="failedAttemptId">Последняя неудачная попытка выбранного этапа; пустой ID отклоняется.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат; <see langword="null"/> не возвращается.</returns>
    public async Task<RenderResumeResult> ExecuteAsync(JobId jobId, Guid failedAttemptId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (failedAttemptId == Guid.Empty)
            return new(RenderResumeStatus.Rejected, "render.resume_attempt_required", "A failed stage attempt ID is required.");
        JobCreationRecord? job = await states.GetAsync(jobId, cancellationToken);
        if (job is null)
            return new(RenderResumeStatus.Rejected, "render.resume_job_missing", "The Job was not found.");
        if (job.Progress.Status == JobStatus.Running && job.Progress.Stage == resumeStage)
            return new(RenderResumeStatus.AlreadyRunning, null, null);
        if (job.Progress.Status != JobStatus.Failed || job.Progress.Stage != resumeStage)
            return new(RenderResumeStatus.Rejected, "render.resume_state_invalid", $"Only Failed/{resumeStage} can be resumed by this operation.");

        StageAttemptRecord? attempt = await attempts.GetLatestAsync(jobId, resumeStage, cancellationToken);
        if (attempt is null || attempt.AttemptId != failedAttemptId || attempt.JobId != jobId
            || attempt.VariantId != job.VariantId || attempt.Stage != resumeStage
            || attempt.Status != StageAttemptStatus.Permanent || attempt.CompletedAt is null)
            return new(RenderResumeStatus.Rejected, "render.resume_attempt_mismatch", "The latest completed failed stage attempt does not match.");

        if (job.CurrentApprovedEditPlanRevisionId is not RevisionId revisionId)
            return new(RenderResumeStatus.Rejected, "render.resume_plan_missing", "An approved edit plan is required.");
        EditPlanRevision? revision = await plans.GetAsync(revisionId, cancellationToken);
        if (revision is null)
            return new(RenderResumeStatus.Rejected, "render.resume_plan_missing", "The approved edit plan was not found.");
        if (revision.RevisionId != revisionId || revision.JobId != jobId || revision.VariantId != job.VariantId
            || revision.Plan.RevisionId != revisionId || revision.Plan.JobId != jobId || revision.Plan.VariantId != job.VariantId
            || !string.Equals(revision.PlanHash,
                EditPlanRevisionIdentity.CalculateHash(revision.Plan, revision.Presentation, revision.Audit), StringComparison.OrdinalIgnoreCase))
            return new(RenderResumeStatus.Rejected, "render.resume_plan_mismatch", "Approved plan identity or content hash does not match.");

        JobStateTransitionResult transition = await states.TryResumeRenderingAsync(jobId, job.VariantId,
            revisionId, failedAttemptId, resumeStage == ProductionStage.Rendering
                ? job.Progress.ResumeRendering() : job.Progress.ResumeCritique(), cancellationToken);
        return transition is JobStateTransitionResult.Applied
            ? new(RenderResumeStatus.Resumed, null, null)
            : new(RenderResumeStatus.Rejected, "render.resume_conflict", "The Job changed during recovery or is being cleaned up.");
    }
}
