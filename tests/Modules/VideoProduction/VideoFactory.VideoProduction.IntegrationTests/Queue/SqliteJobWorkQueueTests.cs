using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Jobs.Cancellation;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Infrastructure.Queue;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.IntegrationTests.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Queue;

public sealed class SqliteJobWorkQueueTests
{
    [Theory]
    [InlineData(AiFailureKind.AuthenticationRequired)]
    [InlineData(AiFailureKind.QuotaExceeded)]
    public async Task OwnerCanCancelWaitingJobWithoutAnotherStageCall(AiFailureKind reason)
    {
        await using var database = await TemporarySqliteDatabase.CreateAsync();
        var created = await CreateJobAsync(database, 42);
        var operations = new SqliteAiOperationStore(database.ConnectionString);
        await operations.TryBeginAsync("cancel-wait", CancellationToken.None);
        var denied = new AiReply(null, null, new(reason, "wait", "Wait indefinitely."));
        await operations.CompleteAsync("cancel-wait", denied, CancellationToken.None);
        var stages = new WaitingStage(denied with { Operation = new("cancel-wait", 1) });
        var queue = new SqliteJobWorkQueue(database.ConnectionString);
        var cancellations = new SqliteJobCancellationStore(database.ConnectionString);
        var processor = new SequentialJobProcessor(queue, new SqliteJobStateStore(database.ConnectionString),
            new SqliteStageAttemptStore(database.ConnectionString), stages, cancellationStore: cancellations, aiWaitStore: queue);
        async Task<bool> Run() => await processor.ProcessNextAsync("worker", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10), 1, CancellationToken.None);
        await Run();
        using var coordinator = new JobCancellationCoordinator();
        var cancel = new CancelJobUseCase(cancellations, coordinator);
        Assert.IsType<JobCancellationResult.NoActiveJob>(await cancel.ExecuteAsync(43, CancellationToken.None));
        Assert.IsType<JobCancellationResult.Requested>(await cancel.ExecuteAsync(42, CancellationToken.None));
        Assert.True(await Run());
        Assert.Equal(JobStatus.Cancelled, (await new SqliteJobStateStore(database.ConnectionString).GetAsync(created.JobId, CancellationToken.None))!.Progress.Status);
        Assert.Equal(1, stages.Calls);
        Assert.False(await Run());
    }

    [Fact]
    public async Task ProcessorPersistsWaitWithoutConsumingStageRetryBudgetAndContinuesAfterAuthentication()
    {
        await using var database = await TemporarySqliteDatabase.CreateAsync();
        var created = await CreateJobAsync(database);
        var operations = new SqliteAiOperationStore(database.ConnectionString);
        await operations.TryBeginAsync("processor-auth", CancellationToken.None);
        var denied = new AiReply(null, null, new(AiFailureKind.AuthenticationRequired, "auth", "Login required."));
        await operations.CompleteAsync("processor-auth", denied, CancellationToken.None);
        var stages = new WaitingStage(denied with { Operation = new("processor-auth", 1) });
        var queue = new SqliteJobWorkQueue(database.ConnectionString);
        var attempts = new SqliteStageAttemptStore(database.ConnectionString);
        var processor = new SequentialJobProcessor(queue, new SqliteJobStateStore(database.ConnectionString), attempts,
            stages, aiWaitStore: queue);
        async Task<bool> Run() => await processor.ProcessNextAsync("worker", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(10), 1, CancellationToken.None);
        Assert.True(await Run());
        Assert.False(await Run());
        Assert.Equal(0, await attempts.CountCurrentVisitAttemptsAsync(created.JobId, ProductionStage.Preparation, CancellationToken.None));
        Assert.True(await operations.ConfirmAuthenticationAsync("processor-auth", 1, CancellationToken.None));
        Assert.True(await Run());
        var job = await new SqliteJobStateStore(database.ConnectionString).GetAsync(created.JobId, CancellationToken.None);
        Assert.Equal(ProductionStage.Analysis, job!.Progress.Stage);
        Assert.Equal(JobStatus.Running, job.Progress.Status);
        Assert.Equal(2, stages.Calls);
    }

    private sealed class WaitingStage(AiReply reply) : IJobStageExecutor
    {
        public int Calls { get; private set; }
        public Task<StageExecutionResult> ExecuteAsync(JobCreationRecord job, CancellationToken cancellationToken) =>
            Task.FromResult(++Calls == 1 ? StageExecutionResult.WaitingForAi(reply) : StageExecutionResult.Success());
    }
    [Fact]
    public async Task AiWaitSurvivesRestartAndReleasesJobOnlyAtDueTime()
    {
        await using var database = await TemporarySqliteDatabase.CreateAsync();
        var created = await CreateJobAsync(database);
        var clock = new TestClock(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var queue = new SqliteJobWorkQueue(database.ConnectionString, clock);
        var job = await queue.TryClaimNextAsync("worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        IAiOperationStore operations = new SqliteAiOperationStore(database.ConnectionString);
        await operations.TryBeginAsync("wait", CancellationToken.None);
        await operations.CompleteAsync("wait", new(null, null,
            new(AiFailureKind.QuotaExceeded, "quota", "Wait.", clock.Now.AddMinutes(15))), CancellationToken.None);
        Assert.True(await queue.TryWaitAsync(created.JobId, job!.Progress.Stage, "worker", new("wait", 1), CancellationToken.None));
        Assert.Equal(JobStatus.WaitingForAi, (await new SqliteJobStateStore(database.ConnectionString).GetAsync(created.JobId, CancellationToken.None))!.Progress.Status);
        var reopened = new SqliteJobWorkQueue(database.ConnectionString, clock);
        clock.Now = clock.Now.AddMinutes(14);
        Assert.Null(await reopened.TryClaimNextAsync("new-worker", TimeSpan.FromMinutes(1), CancellationToken.None));
        clock.Now = clock.Now.AddMinutes(1);
        var resumed = await reopened.TryClaimNextAsync("new-worker", TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.NotNull(resumed);
        Assert.Equal(created.JobId, resumed.JobId);
        Assert.Equal(job.Progress.Stage, resumed.Progress.Stage);
        Assert.Equal(JobStatus.Running, resumed.Progress.Status);
        Assert.Null(await queue.TryClaimNextAsync("competitor", TimeSpan.FromMinutes(1), CancellationToken.None));
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task QueuedJobIsClaimedAndMarkedRunning()
    {
        await using TemporarySqliteDatabase database =
            await TemporarySqliteDatabase.CreateAsync();
        CreateJobResult.Succeeded created = await CreateJobAsync(database);
        SqliteJobWorkQueue queue = new(database.ConnectionString);

        JobCreationRecord? claimed = await queue.TryClaimNextAsync(
            "worker-1",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        Assert.NotNull(claimed);
        Assert.Equal(created.JobId, claimed.JobId);
        Assert.Equal(JobStatus.Running, claimed.Progress.Status);
        Assert.Equal(ProductionStage.Preparation, claimed.Progress.Stage);
        Assert.True(await queue.TryHeartbeatAsync(
            created.JobId,
            "worker-1",
            CancellationToken.None));
    }

    [Fact]
    public async Task SameWorkerCanClaimItsRunningJobForTheNextStage()
    {
        await using TemporarySqliteDatabase database =
            await TemporarySqliteDatabase.CreateAsync();
        CreateJobResult.Succeeded created = await CreateJobAsync(database);
        SqliteJobWorkQueue queue = new(database.ConnectionString);

        Assert.NotNull(await queue.TryClaimNextAsync(
            "worker-1",
            TimeSpan.FromMinutes(1),
            CancellationToken.None));

        JobCreationRecord? continued = await queue.TryClaimNextAsync(
            "worker-1",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        Assert.NotNull(continued);
        Assert.Equal(created.JobId, continued.JobId);
    }

    [Fact]
    public async Task StaleRunningJobIsRecoveredWithSameVariantAndStage()
    {
        await using TemporarySqliteDatabase database =
            await TemporarySqliteDatabase.CreateAsync();
        CreateJobResult.Succeeded created = await CreateJobAsync(database);

        SqliteJobStateStore stateStore = new(database.ConnectionString);
        JobProgress running = JobProgress.Create(ProductionMode.Fast).Start();
        Assert.IsType<VideoFactory.VideoProduction.Application.Jobs.State.JobStateTransitionResult.Applied>(
            await stateStore.TryTransitionAsync(
                created.JobId,
                JobStatus.Queued,
                ProductionStage.Preparation,
                running,
                CancellationToken.None));

        await using SqliteConnection connection = new(database.ConnectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "UPDATE jobs SET heartbeat_at = $heartbeatAt, lease_owner = $owner WHERE job_id = $jobId;";
        command.Parameters.AddWithValue("$heartbeatAt", DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"));
        command.Parameters.AddWithValue("$owner", "dead-worker");
        command.Parameters.AddWithValue("$jobId", created.JobId.ToString());
        await command.ExecuteNonQueryAsync();

        SqliteJobWorkQueue queue = new(database.ConnectionString);
        JobCreationRecord? recovered = await queue.TryClaimNextAsync(
            "new-worker",
            TimeSpan.FromSeconds(60),
            CancellationToken.None);

        Assert.NotNull(recovered);
        Assert.Equal(created.JobId, recovered.JobId);
        Assert.Equal(created.VariantId, recovered.VariantId);
        Assert.Equal(ProductionStage.Preparation, recovered.Progress.Stage);
    }

    private static async Task<CreateJobResult.Succeeded> CreateJobAsync(
        TemporarySqliteDatabase database, long? telegramUserId = null)
    {
        ArtifactId artifactId = ArtifactId.New();
        SqliteArtifactStore artifactStore = new(database.ConnectionString);
        ArtifactRegistrationResult registration = await artifactStore.RegisterAsync(
            new ArtifactRecord(
                artifactId,
                "OriginalVideo",
                "jobs/source/original.mp4",
                "hash",
                10,
                "{}",
                null,
                "test"),
            CancellationToken.None);
        Assert.IsType<ArtifactRegistrationResult.Created>(registration);

        CreateJobUseCase useCase = new(new SqliteJobCreationStore(database.ConnectionString));
        CreateJobResult result = await useCase.ExecuteAsync(
            new CreateJobCommand(
                artifactId,
                "Сделай динамично",
                new ProductionSettings(null, true, false), telegramUserId));
        return Assert.IsType<CreateJobResult.Succeeded>(result);
    }
}
