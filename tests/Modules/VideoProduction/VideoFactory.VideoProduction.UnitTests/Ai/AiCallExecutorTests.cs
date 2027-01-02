using System.Collections.Concurrent;
using VideoFactory.VideoProduction.Application.Ai;

namespace VideoFactory.VideoProduction.UnitTests.Ai;

public sealed class AiCallExecutorTests
{
    [Theory]
    [InlineData("codex.authentication_required")]
    [InlineData("unauthorized")]
    [InlineData("codex.httpConnectionFailed.401")]
    public async Task AuthenticationWaitIsBoundToPersistedAttemptByTrustedExecutor(string code)
    {
        var store = new MemoryOperations();
        var recovery = new Recovery(store);
        var provider = new FakeProvider("codex", AiBillingKind.ChatGptPlan)
            { Failure = new(AiFailureKind.AuthenticationRequired, code, "Login required.") };
        var executor = new AiCallExecutor([provider], store, authenticationRecovery: recovery);
        var result = await executor.ExecuteAsync(Request(), new(new("codex", "model")), Valid, CancellationToken.None);
        Assert.Equal(result.Operation, Assert.Single(recovery.Waiting));
        Assert.Equal(1, recovery.Waiting[0].AttemptNumber);
        await executor.ExecuteAsync(Request(), new(new("codex", "model")), Valid, CancellationToken.None);
        Assert.Equal(2, recovery.Waiting.Count);
        Assert.Equal(1, provider.Calls);
    }

    [Fact]
    public async Task CachedResponseMustPassCurrentApplicationValidationWithoutAnotherCall()
    {
        var provider = new FakeProvider("codex", AiBillingKind.ChatGptPlan);
        var executor = new AiCallExecutor([provider], new MemoryOperations());
        var route = new AiRoute(new("codex", "model"));
        await executor.ExecuteAsync(Request(), route, Valid, CancellationToken.None);

        var result = await executor.ExecuteAsync(Request(), route, _ => false, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(AiFailureKind.InvalidResponse, result.Failure?.Kind);
        Assert.Equal(1, provider.Calls);
        Assert.NotNull(result.Usage);
    }

    [Fact]
    public async Task FallbackSharesThreeAttemptLimitWithPrimary()
    {
        var primary = new FakeProvider("codex", AiBillingKind.ChatGptPlan) { TransientCalls = 10 };
        var fallback = new FakeProvider("deepseek", AiBillingKind.MeteredApi) { TransientCalls = 10 };
        var result = await new AiCallExecutor([primary, fallback], new MemoryOperations()).ExecuteAsync(Request(),
            new(new("codex", "model"), new("deepseek", "model"), true), Valid, CancellationToken.None);

        Assert.Equal(AiFailureKind.Retryable, result.Failure?.Kind);
        Assert.Equal(2, primary.Calls);
        Assert.Equal(1, fallback.Calls);
    }

    [Fact]
    public async Task ConfirmedTransientFailureIsRetriedWithinOneLogicalOperation()
    {
        var provider = new FakeProvider("deepseek", AiBillingKind.MeteredApi) { TransientCalls = 1 };
        var result = await new AiCallExecutor([provider], new MemoryOperations()).ExecuteAsync(Request(),
            new(new("deepseek", "model")), Valid, CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.Equal(2, provider.Calls);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task QuotaUsesPaidFallbackOnlyWithExplicitPermission(bool allow, int expectedCalls)
    {
        var primary = new FakeProvider("codex", AiBillingKind.ChatGptPlan)
            { Failure = new(AiFailureKind.QuotaExceeded, "usageLimitExceeded", "Quota exhausted.") };
        var paid = new FakeProvider("deepseek", AiBillingKind.MeteredApi);
        var result = await new AiCallExecutor([primary, paid], new MemoryOperations()).ExecuteAsync(Request(),
            new(new("codex", "vision"), new("deepseek", "vision"), allow), Valid, CancellationToken.None);
        Assert.Equal(expectedCalls, paid.Calls);
        Assert.Equal(allow, result.IsSuccess);
    }

    [Fact]
    public async Task ValidatedSubscriptionResultIsReusedWithoutInventingMonetaryCost()
    {
        var provider = new FakeProvider("codex", AiBillingKind.ChatGptPlan);
        var executor = new AiCallExecutor([provider], new MemoryOperations());
        var first = await executor.ExecuteAsync(Request(), new(new("codex", "test-model")), Valid, CancellationToken.None);
        var second = await executor.ExecuteAsync(Request(), new(new("codex", "test-model")), Valid, CancellationToken.None);
        Assert.True(first.IsSuccess);
        Assert.Equal(first.Json, second.Json);
        Assert.Equal(1, provider.Calls);
        Assert.Null(first.Usage!.ActualCostUsd);
    }

    private static AiRequest Request() => new("owner:test:input-v1", "Return a JSON object.", "test input", "{}", [], 128, 0.05m);
    private static bool Valid(string json) => json == "{\"ok\":true}";

    private sealed class FakeProvider(string id, AiBillingKind billing) : IAiProvider
    {
        public string Id => id;
        public AiBillingKind Billing => billing;
        public bool SupportsImages => true;
        public int Calls { get; private set; }
        public AiFailure? Failure { get; init; }
        public int TransientCalls { get; init; }
        public Task<decimal?> EstimateCostAsync(AiRequest request, string model, CancellationToken token) =>
            Task.FromResult<decimal?>(billing == AiBillingKind.MeteredApi ? 0.01m : null);
        public Task<AiReply> ExecuteAsync(AiRequest request, string model, CancellationToken token)
        {
            Calls++;
            if (Calls <= TransientCalls)
                return Task.FromResult(new AiReply(null, null, new AiFailure(AiFailureKind.Retryable, "not_sent", "Request was not processed.")));
            return Task.FromResult(Failure is null
                ? new AiReply("{\"ok\":true}", new(billing, 10, 5, billing == AiBillingKind.MeteredApi ? 0.01m : null), null)
                : new AiReply(null, null, Failure));
        }
    }

    private sealed class MemoryOperations : IAiOperationStore
    {
        public Task<bool> TryResumeAsync(string key, int expectedAttemptNumber, DateTimeOffset now, CancellationToken token) => Task.FromResult(false);
        public Task<bool> ConfirmAuthenticationAsync(string key, int expectedAttemptNumber, CancellationToken token) => Task.FromResult(false);
        public Task<IReadOnlyList<AiOperation>> GetHistoryAsync(string key, CancellationToken token) => Task.FromResult<IReadOnlyList<AiOperation>>([]);
        public Task CompleteAttemptAsync(string key, int attemptNumber, AiReply reply, CancellationToken token) => CompleteAsync(key, reply, token);
        private readonly ConcurrentDictionary<string, AiOperation> items = new();
        public Task<AiOperation?> TryBeginAsync(string key, CancellationToken token) =>
            Task.FromResult(items.TryAdd(key, new(key, AiOperationStatus.Started, null)) ? null : items[key]);
        public Task CompleteAsync(string key, AiReply reply, CancellationToken token)
        {
            items[key] = new(key, AiOperationStatus.Completed, reply);
            return Task.CompletedTask;
        }
    }

    private sealed class Recovery(MemoryOperations operations) : IChatGptAuthenticationRecovery
    {
        public List<AiOperationReference> Waiting { get; } = [];
        public async Task<bool> TrackWaitAsync(AiOperationReference operation, CancellationToken token)
        {
            var stored = await operations.TryBeginAsync(operation.Key, token);
            Assert.Equal(AiOperationStatus.Completed, stored!.Status);
            Waiting.Add(operation);
            return true;
        }
    }
}
