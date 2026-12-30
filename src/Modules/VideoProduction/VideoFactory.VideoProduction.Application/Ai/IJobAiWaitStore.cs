using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;

namespace VideoFactory.VideoProduction.Application.Ai;

/// <summary>Атомарно сохраняет ожидание AI и освобождает аренду текущего задания.</summary>
public interface IJobAiWaitStore
{
    /// <summary>Переводит принадлежащий обработчику этап в ожидание подтверждённого отказа. false означает конфликт состояния либо неподходящий отказ; строки и operation не допускают null.</summary>
    Task<bool> TryWaitAsync(JobId jobId, ProductionStage stage, string workerId,
        AiOperationReference operation, CancellationToken cancellationToken);
}
