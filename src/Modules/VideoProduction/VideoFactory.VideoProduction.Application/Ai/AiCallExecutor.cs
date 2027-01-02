using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VideoFactory.VideoProduction.Application.Ai;

/// <summary>Применяет маршрут, бюджет, устойчивый intent/result и ограничения внешних вызовов.</summary>
public sealed class AiCallExecutor
{
    private readonly IReadOnlyDictionary<string, IAiProvider> providers;
    private readonly IAiOperationStore operations;
    private readonly SemaphoreSlim capacity = new(1, 1);
    private readonly TimeSpan timeout;
    private readonly TimeProvider timeProvider;
    private readonly IChatGptAuthenticationRecovery? authenticationRecovery;
    /// <summary>Создаёт исполнитель; провайдеры и хранилище не допускают null.</summary>
    /// <param name="providers">Зарегистрированные адаптеры.</param>
    /// <param name="operations">Устойчивое хранилище истории операций.</param>
    /// <param name="timeout">Общий предел времени одного запуска; null означает 120 секунд.</param>
    /// <param name="timeProvider">Часы проверки срока ожидания; null означает системные часы.</param>
    /// <param name="authenticationRecovery">Привязка ожидания Codex к проверенной регистрации; null отключает автоматическое подтверждение после входа.</param>
    public AiCallExecutor(IEnumerable<IAiProvider> providers, IAiOperationStore operations, TimeSpan? timeout = null, TimeProvider? timeProvider = null,
        IChatGptAuthenticationRecovery? authenticationRecovery = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(operations);
        this.providers = providers.ToDictionary(provider => provider.Id, StringComparer.OrdinalIgnoreCase);
        this.operations = operations;
        this.timeout = timeout ?? TimeSpan.FromSeconds(120);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.authenticationRecovery = authenticationRecovery;
        if (this.timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    /// <summary>Выполняет операцию; validate проверяет прикладной JSON, аргументы не допускают null.</summary>
    public async Task<AiReply> ExecuteAsync(AiRequest request, AiRoute route, Func<string, bool> validate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(route);
        ArgumentNullException.ThrowIfNull(validate);
        if (string.IsNullOrWhiteSpace(request.OperationKey) || request.MaximumOutputTokens <= 0 || request.RemainingBudgetUsd < 0 || request.Images.IsDefault)
            return Failure(AiFailureKind.Permanent, "ai.request_invalid", "AI request bounds are invalid.");
        if (!providers.TryGetValue(route.Primary.Provider, out IAiProvider? provider)
            || !provider.SupportsImages && !request.Images.IsEmpty)
            return Failure(AiFailureKind.Unavailable, "ai.provider_unavailable", "The selected provider or image capability is unavailable.");
        await capacity.WaitAsync(cancellationToken);
        try
        {
            string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                request.OperationKey, request.Instructions, request.Input, request.OutputSchema, request.MaximumOutputTokens,
                images = request.Images.Select(image => new { image.Id, image.Sha256 }), route
            }))));
            AiOperation? existing = await operations.TryBeginAsync(key, cancellationToken);
            int attemptNumber = 1;
            if (existing is not null)
            {
                if (await operations.TryResumeAsync(key, existing.AttemptNumber, timeProvider.GetUtcNow(), cancellationToken))
                    attemptNumber = existing.AttemptNumber + 1;
                else
                {
                    await TrackAuthenticationWaitAsync(existing.Reply, new(key, existing.AttemptNumber), route, cancellationToken);
                    return (existing.Status == AiOperationStatus.Completed && existing.Reply is { } reply
                        ? Validate(reply, validate) : Failure(AiFailureKind.UnknownOutcome, "ai.outcome_unknown", "The previous operation may have executed; automatic replay is blocked."))
                        with { Operation = new(key, existing.AttemptNumber) };
                }
            }
            AiReply result;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                var primary = await InvokeAsync(provider, request, route.Primary.Model, 2, deadline.Token);
                result = primary.Reply;
                if (result.Failure?.Kind is AiFailureKind.QuotaExceeded or AiFailureKind.Unavailable or AiFailureKind.Retryable
                    && route.Fallback is { } fallback && providers.TryGetValue(fallback.Provider, out var reserve)
                    && (reserve.Billing != AiBillingKind.MeteredApi || route.AllowPaidFallback)
                    && (reserve.SupportsImages || request.Images.IsEmpty))
                    result = (await InvokeAsync(reserve, request with
                    { RemainingBudgetUsd = Math.Max(0, request.RemainingBudgetUsd - (result.Usage?.ActualCostUsd ?? 0)) },
                        fallback.Model, Math.Min(2, 3 - primary.Attempts), deadline.Token)).Reply;
                result = Validate(result, validate);
            }
            catch (OperationCanceledException)
            {
                result = Failure(AiFailureKind.UnknownOutcome, "ai.interrupted", "The operation was interrupted and may have consumed provider quota.");
            }
            using var persistence = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await operations.CompleteAttemptAsync(key, attemptNumber, result, persistence.Token);
            await TrackAuthenticationWaitAsync(result, new(key, attemptNumber), route, persistence.Token);
            return result with { Operation = new(key, attemptNumber) };
        }
        finally { capacity.Release(); }
    }

    private async Task TrackAuthenticationWaitAsync(AiReply? reply, AiOperationReference operation, AiRoute route, CancellationToken token)
    {
        if (authenticationRecovery is not null && reply?.Failure is { Kind: AiFailureKind.AuthenticationRequired }
            && (route.Primary.Provider.Equals("codex", StringComparison.OrdinalIgnoreCase)
                || route.Fallback?.Provider.Equals("codex", StringComparison.OrdinalIgnoreCase) == true))
            await authenticationRecovery.TrackWaitAsync(operation, token);
    }

    private static AiReply Failure(AiFailureKind kind, string code, string message) => new(null, null, new(kind, code, message));

    private static AiReply Validate(AiReply reply, Func<string, bool> validate) =>
        reply.IsSuccess && !validate(reply.Json!)
            ? new(null, reply.Usage, new(AiFailureKind.InvalidResponse, "ai.response_invalid", "The final response failed application validation."))
            : reply;

    private static async Task<(AiReply Reply, int Attempts)> InvokeAsync(IAiProvider provider, AiRequest request,
        string model, int maximumAttempts, CancellationToken token)
    {
        decimal? estimate = await provider.EstimateCostAsync(request, model, token);
        if (provider.Billing == AiBillingKind.MeteredApi && (estimate is null || estimate < 0))
            return (Failure(AiFailureKind.Unavailable, "ai.estimate_unavailable", "Metered API requires a known cost estimate."), 0);
        if (estimate > request.RemainingBudgetUsd)
            return (Failure(AiFailureKind.CostApprovalRequired, "ai.cost_approval_required", "The estimated call exceeds the authorized remaining API budget."), 0);
        for (int attempt = 0; ; attempt++)
        {
            AiReply reply = await provider.ExecuteAsync(request, model, token);
            if (reply.Failure?.Kind != AiFailureKind.Retryable || attempt + 1 >= maximumAttempts)
                return (reply, attempt + 1);
            // Повторяется только явно классифицированный отказ до обработки; неопределённый исход сюда не попадает.
            await Task.Delay(TimeSpan.FromMilliseconds(250 + Random.Shared.Next(50)), token);
        }
    }
}
