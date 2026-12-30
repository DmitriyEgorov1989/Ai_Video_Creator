using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Storage;

public sealed class SqliteAiOperationStoreTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"ai-operations-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={path};Pooling=False";

    [Fact]
    public async Task ExecutorResumesQuotaAfterDeadlineAcrossRestart()
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        var clock = new TestClock(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var provider = new QuotaProvider(clock.GetUtcNow().AddMinutes(15));
        var request = new AiRequest("quota-executor", "JSON", "synthetic", "{}", [], 128, 0);
        var route = new AiRoute(new("quota", "model"));
        AiCallExecutor CreateExecutor() => new([provider], new SqliteAiOperationStore(ConnectionString), timeProvider: clock);
        Assert.Equal(AiFailureKind.QuotaExceeded, (await CreateExecutor().ExecuteAsync(request, route, _ => true, CancellationToken.None)).Failure?.Kind);
        clock.Now = clock.Now.AddMinutes(14);
        Assert.False((await CreateExecutor().ExecuteAsync(request, route, _ => true, CancellationToken.None)).IsSuccess);
        Assert.Equal(1, provider.Calls);
        clock.Now = clock.Now.AddMinutes(1);
        var concurrent = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            CreateExecutor().ExecuteAsync(request, route, _ => true, CancellationToken.None))));
        Assert.Contains(concurrent, reply => reply.IsSuccess);
        Assert.Equal(2, provider.Calls);
        Assert.True((await CreateExecutor().ExecuteAsync(request, route, _ => true, CancellationToken.None)).IsSuccess);
        Assert.Equal(2, provider.Calls);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class QuotaProvider(DateTimeOffset retryAt) : IAiProvider
    {
        public string Id => "quota";
        public AiBillingKind Billing => AiBillingKind.ChatGptPlan;
        public bool SupportsImages => false;
        private int calls;
        public int Calls => calls;
        public Task<decimal?> EstimateCostAsync(AiRequest request, string model, CancellationToken cancellationToken) => Task.FromResult<decimal?>(null);
        public Task<AiReply> ExecuteAsync(AiRequest request, string model, CancellationToken cancellationToken) =>
            Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? new AiReply(null, null, new(AiFailureKind.QuotaExceeded, "quota", "Wait.", retryAt))
                : new AiReply("{}", null, null));
    }

    [Theory]
    [InlineData(AiFailureKind.UnknownOutcome)]
    [InlineData(AiFailureKind.Permanent)]
    [InlineData(AiFailureKind.InvalidResponse)]
    [InlineData(AiFailureKind.CostApprovalRequired)]
    public async Task NonWaitingOutcomeCannotBeResumedOrAuthorized(AiFailureKind kind)
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
        await store.TryBeginAsync("blocked", CancellationToken.None);
        Assert.False(await store.TryResumeAsync("blocked", 1, DateTimeOffset.UtcNow, CancellationToken.None));
        await store.CompleteAttemptAsync("blocked", 1, new(null, null, new(kind, "blocked", "Blocked.", DateTimeOffset.UnixEpoch)), CancellationToken.None);
        Assert.False(await store.ConfirmAuthenticationAsync("blocked", 1, CancellationToken.None));
        Assert.False(await store.TryResumeAsync("blocked", 1, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Single(await store.GetHistoryAsync("blocked", CancellationToken.None));
    }

    [Fact]
    public async Task MigrationTwentySevenPreservesVersionTwentySixResultsAndPendingOperations()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL);
            INSERT INTO schema_migrations SELECT value, 'existing' FROM json_each('[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26]');
            CREATE TABLE ai_operations(operation_key TEXT PRIMARY KEY, status TEXT NOT NULL, result_json TEXT NULL, started_at TEXT NOT NULL, completed_at TEXT NULL);
            INSERT INTO ai_operations VALUES ('old-success', 'completed', '{"json":"{}","usage":null,"failure":null}', '2026-01-01', '2026-01-02');
            INSERT INTO ai_operations VALUES ('old-pending', 'started', NULL, '2026-01-01', NULL);
            INSERT INTO ai_operations VALUES ('old-quota', 'completed', '{"json":null,"usage":null,"failure":{"kind":2,"code":"quota","message":"Wait.","retryAtUtc":"2026-01-02T00:00:00Z"}}', '2026-01-01', '2026-01-01');
            """;
        await command.ExecuteNonQueryAsync();
        var runner = new SqliteMigrationRunner(ConnectionString);
        await runner.InitializeAsync(CancellationToken.None);
        await runner.InitializeAsync(CancellationToken.None);
        IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
        Assert.Equal("{}", (await store.TryBeginAsync("old-success", CancellationToken.None))!.Reply!.Json);
        Assert.Equal(AiOperationStatus.Started, (await store.TryBeginAsync("old-pending", CancellationToken.None))!.Status);
        Assert.True(await store.TryResumeAsync("old-quota", 1, new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), CancellationToken.None));
        command.CommandText = "SELECT result_json FROM ai_operations WHERE operation_key = 'old-success';";
        Assert.Equal("{\"json\":\"{}\",\"usage\":null,\"failure\":null}", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task AuthenticationConfirmationAppliesOnlyToOneAttemptAndLateReplyCannotOverwriteHistory()
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
        await store.TryBeginAsync("auth", CancellationToken.None);
        var denied = new AiReply(null, null, new(AiFailureKind.AuthenticationRequired, "auth", "Login required."));
        await store.CompleteAttemptAsync("auth", 1, denied, CancellationToken.None);
        Assert.False(await store.TryResumeAsync("auth", 1, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.True(await store.ConfirmAuthenticationAsync("auth", 1, CancellationToken.None));
        Assert.True(await store.TryResumeAsync("auth", 1, DateTimeOffset.UtcNow, CancellationToken.None));
        await store.CompleteAttemptAsync("auth", 1, new("{}", null, null), CancellationToken.None);
        Assert.Equal(AiOperationStatus.Started, (await store.TryBeginAsync("auth", CancellationToken.None))!.Status);
        await store.CompleteAttemptAsync("auth", 2, denied, CancellationToken.None);
        Assert.False(await store.ConfirmAuthenticationAsync("auth", 1, CancellationToken.None));
        Assert.False(await store.TryResumeAsync("auth", 2, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.All(await store.GetHistoryAsync("auth", CancellationToken.None), attempt => Assert.Equal(denied, attempt.Reply));
    }

    [Fact]
    public async Task QuotaResumeIsDueTimeBoundedAndAtomicWithPreservedHistory()
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
        var now = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await store.TryBeginAsync("quota", CancellationToken.None);
        var quota = new AiReply(null, null, new(AiFailureKind.QuotaExceeded, "quota", "Wait.", now.AddMinutes(15)));
        await store.CompleteAttemptAsync("quota", 1, quota, CancellationToken.None);
        Assert.False(await store.TryResumeAsync("quota", 1, now.AddMinutes(14), CancellationToken.None));

        var resumed = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            new SqliteAiOperationStore(ConnectionString).TryResumeAsync("quota", 1, now.AddMinutes(15), CancellationToken.None))));
        Assert.Single(resumed, value => value);
        var history = await store.GetHistoryAsync("quota", CancellationToken.None);
        Assert.Equal(2, history.Count);
        Assert.Equal(quota, history[0].Reply);
        Assert.Equal(new AiOperation("quota", AiOperationStatus.Started, null, 2), history[1]);
    }

    [Fact]
    public async Task VersionTwentySixUpgradesExistingDatabaseWithoutChangingExistingData()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE schema_migrations (version INTEGER PRIMARY KEY, applied_at TEXT NOT NULL);
            INSERT INTO schema_migrations
            SELECT value, 'existing' FROM json_each('[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,25]');
            CREATE TABLE existing_data (value TEXT NOT NULL);
            INSERT INTO existing_data VALUES ('preserved');
            """;
        await command.ExecuteNonQueryAsync();
        var runner = new SqliteMigrationRunner(ConnectionString);
        await runner.InitializeAsync(CancellationToken.None);
        await runner.InitializeAsync(CancellationToken.None);

        command.CommandText = "SELECT value FROM existing_data;";
        Assert.Equal("preserved", await command.ExecuteScalarAsync());
        command.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE version = 26;";
        Assert.Equal(1L, await command.ExecuteScalarAsync());
        command.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE applied_at = 'existing';";
        Assert.Equal(25L, await command.ExecuteScalarAsync());
        Assert.Null(await new SqliteAiOperationStore(ConnectionString).TryBeginAsync("upgraded", CancellationToken.None));
    }

    [Fact]
    public async Task ReopeningPreservesStartedOperationAndCompletedResult()
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore first = new SqliteAiOperationStore(ConnectionString);
        Assert.Null(await first.TryBeginAsync("operation", CancellationToken.None));

        IAiOperationStore reopened = new SqliteAiOperationStore(ConnectionString);
        Assert.Equal(new AiOperation("operation", AiOperationStatus.Started, null),
            await reopened.TryBeginAsync("operation", CancellationToken.None));
        var reply = new AiReply("{\"ok\":true}", new(AiBillingKind.ChatGptPlan, 10, 5, null), null);
        await reopened.CompleteAsync("operation", reply, CancellationToken.None);

        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore afterRestart = new SqliteAiOperationStore(ConnectionString);
        Assert.Equal(new AiOperation("operation", AiOperationStatus.Completed, reply),
            await afterRestart.TryBeginAsync("operation", CancellationToken.None));
    }

    [Fact]
    public async Task RepeatedCompletionCannotReplaceFirstConfirmedResult()
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
        await store.TryBeginAsync("immutable", CancellationToken.None);
        var first = new AiReply("{\"value\":1}", new(AiBillingKind.MeteredApi, 10, 5, 0.001m), null);
        await store.CompleteAsync("immutable", first, CancellationToken.None);
        await store.CompleteAsync("immutable", first, CancellationToken.None);
        await store.CompleteAsync("immutable", new("{\"value\":2}", null, null), CancellationToken.None);

        Assert.Equal(first, (await store.TryBeginAsync("immutable", CancellationToken.None))!.Reply);
    }

    public void Dispose()
    {
        File.Delete(path);
        File.Delete(path + "-wal");
        File.Delete(path + "-shm");
    }

    [Fact]
    public async Task ConcurrentStoresHaveExactlyOneOwnerOfNewOperation()
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
            return await store.TryBeginAsync("concurrent", CancellationToken.None);
        })).ToArray();
        start.SetResult();

        var results = await Task.WhenAll(attempts);
        Assert.Single(results, result => result is null);
        Assert.Equal(7, results.Count(result => result?.Status == AiOperationStatus.Started));
    }

    [Theory]
    [InlineData(AiFailureKind.AuthenticationRequired)]
    [InlineData(AiFailureKind.QuotaExceeded)]
    [InlineData(AiFailureKind.UnknownOutcome)]
    public async Task FailureAndRetryTimeSurviveReopening(AiFailureKind kind)
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        IAiOperationStore store = new SqliteAiOperationStore(ConnectionString);
        await store.TryBeginAsync("failure", CancellationToken.None);
        var reply = new AiReply(null, new(AiBillingKind.ChatGptPlan, null, null, null),
            new(kind, "provider_code", "Synthetic diagnostic.", new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero)));
        await store.CompleteAsync("failure", reply, CancellationToken.None);

        var reopened = await new SqliteAiOperationStore(ConnectionString).TryBeginAsync("failure", CancellationToken.None);
        Assert.Equal(reply, reopened!.Reply);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutorRestartNeverRepeatsSuccessfulOrUnconfirmedCall(bool interrupt)
    {
        await new SqliteMigrationRunner(ConnectionString).InitializeAsync(CancellationToken.None);
        var provider = new RestartProvider(interrupt);
        var request = new AiRequest("restart", "Return JSON.", "Synthetic input", "{}", [], 128, 0);
        var route = new AiRoute(new("test", "model"));
        var first = new AiCallExecutor([provider], new SqliteAiOperationStore(ConnectionString));
        if (interrupt)
            await Assert.ThrowsAsync<IOException>(() => first.ExecuteAsync(request, route, _ => true, CancellationToken.None));
        else
            Assert.True((await first.ExecuteAsync(request, route, _ => true, CancellationToken.None)).IsSuccess);

        var restarted = new AiCallExecutor([provider], new SqliteAiOperationStore(ConnectionString));
        var result = await restarted.ExecuteAsync(request, route, _ => true, CancellationToken.None);
        Assert.Equal(1, provider.Calls);
        if (interrupt)
            Assert.Equal(AiFailureKind.UnknownOutcome, result.Failure?.Kind);
        else
            Assert.Equal("{\"ok\":true}", result.Json);
    }

    private sealed class RestartProvider(bool interrupt) : IAiProvider
    {
        public string Id => "test";
        public AiBillingKind Billing => AiBillingKind.ChatGptPlan;
        public bool SupportsImages => false;
        public int Calls { get; private set; }
        public Task<decimal?> EstimateCostAsync(AiRequest request, string model, CancellationToken cancellationToken) =>
            Task.FromResult<decimal?>(null);
        public Task<AiReply> ExecuteAsync(AiRequest request, string model, CancellationToken cancellationToken)
        {
            Calls++;
            if (interrupt) throw new IOException("Synthetic interruption before result persistence.");
            return Task.FromResult(new AiReply("{\"ok\":true}", new(Billing, 10, 5, null), null));
        }
    }
}
