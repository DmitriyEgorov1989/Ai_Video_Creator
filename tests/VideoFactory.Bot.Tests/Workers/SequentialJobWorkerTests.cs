using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VideoFactory.Bot.Configuration;
using VideoFactory.Bot.Workers;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Stages;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Infrastructure.Queue;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.Bot.Tests.Workers;

public sealed class SequentialJobWorkerTests
{
    [Fact]
    public async Task UnexpectedStageFailureDoesNotStopWorkerBeforeNextJob()
    {
        string root = Path.Combine(Path.GetTempPath(), $"job-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string connectionString = $"Data Source={Path.Combine(root, "jobs.sqlite")};Pooling=False";

        try
        {
            await new SqliteMigrationRunner(connectionString).InitializeAsync(CancellationToken.None);
            JobCreationRecord failingJob = CreateJob();
            JobCreationRecord succeedingJob = CreateJob();
            SqliteArtifactStore artifactStore = new(connectionString);
            await RegisterSourceAsync(artifactStore, failingJob.Request.PrimarySourceAssetId, "failing.mp4");
            await RegisterSourceAsync(artifactStore, succeedingJob.Request.PrimarySourceAssetId, "succeeding.mp4");
            SqliteJobCreationStore creationStore = new(connectionString);
            Assert.IsType<JobCreationStoreResult.Created>(
                await creationStore.CreateAsync(failingJob, CancellationToken.None));
            Assert.IsType<JobCreationStoreResult.Created>(
                await creationStore.CreateAsync(succeedingJob, CancellationToken.None));
            await SetStageAsync(connectionString, failingJob.JobId, ProductionStage.Planning);
            await SetStageAsync(connectionString, succeedingJob.JobId, ProductionStage.Delivery);

            CompletingExecutor executor = new(failingJob.JobId, succeedingJob.JobId);
            SqliteStageAttemptStore attemptStore = new(connectionString);
            SequentialJobProcessor processor = new(
                new SqliteJobWorkQueue(connectionString),
                new SqliteJobStateStore(connectionString),
                attemptStore,
                executor);
            using SequentialJobWorker worker = new(
                processor,
                new InMemoryJobSignal(),
                Options.Create(new WorkerOptions
                {
                    HeartbeatIntervalSeconds = 1,
                    LeaseTimeoutSeconds = 3,
                    MaxStageAttempts = 1,
                    PollIntervalSeconds = 1
                }),
                NullLogger<SequentialJobWorker>.Instance);

            await worker.StartAsync(CancellationToken.None);
            Task winner = await Task.WhenAny(
                executor.SucceedingJobCompleted,
                worker.ExecuteTask!,
                Task.Delay(TimeSpan.FromSeconds(5)));

            Assert.Same(executor.SucceedingJobCompleted, winner);
            await executor.SucceedingJobCompleted;

            SqliteJobStateStore stateStore = new(connectionString);
            await WaitForStatusAsync(stateStore, succeedingJob.JobId, JobStatus.Completed);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.Equal(
                JobStatus.Failed,
                (await stateStore.GetAsync(failingJob.JobId, CancellationToken.None))?.Progress.Status);
            Assert.Equal(
                JobStatus.Completed,
                (await stateStore.GetAsync(succeedingJob.JobId, CancellationToken.None))?.Progress.Status);
            StageAttemptRecord? failedAttempt = await attemptStore.GetLatestAsync(
                failingJob.JobId,
                ProductionStage.Planning,
                CancellationToken.None);
            Assert.Equal(StageAttemptStatus.Permanent, failedAttempt?.Status);
            Assert.Equal(nameof(InvalidOperationException), failedAttempt?.ErrorCode);
            Assert.Equal("provider payload failed", failedAttempt?.ErrorMessage);
            Assert.Equal(0L, await CountRunningAttemptsAsync(connectionString));

            await worker.StopAsync(CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static JobCreationRecord CreateJob() => new(
        JobId.New(),
        VariantId.New(),
        new JobRequest(
            ArtifactId.New(),
            "Create a short video",
            ProductionMode.Fast,
            new ProductionSettings(null, true, false)),
        JobProgress.Create(ProductionMode.Fast),
        null);

    private static Task RegisterSourceAsync(
        SqliteArtifactStore artifactStore,
        ArtifactId artifactId,
        string relativePath) =>
        artifactStore.RegisterAsync(
            new ArtifactRecord(
                artifactId,
                "OriginalVideo",
                relativePath,
                $"hash-{artifactId}",
                1,
                null,
                null,
                "test"),
            CancellationToken.None);

    private static async Task SetStageAsync(
        string connectionString,
        JobId jobId,
        ProductionStage stage)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            "UPDATE jobs SET status = $status, stage = $stage, effective_mode = $mode WHERE job_id = $jobId;";
        command.Parameters.AddWithValue("$status", (int)JobStatus.Running);
        command.Parameters.AddWithValue("$stage", (int)stage);
        command.Parameters.AddWithValue("$mode", (int)ProductionMode.Fast);
        command.Parameters.AddWithValue("$jobId", jobId.ToString());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<long> CountRunningAttemptsAsync(string connectionString)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM stage_attempts WHERE status = 'Running';";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task WaitForStatusAsync(
        SqliteJobStateStore stateStore,
        JobId jobId,
        JobStatus expectedStatus)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        while (!timeout.IsCancellationRequested)
        {
            JobCreationRecord? job = await stateStore.GetAsync(jobId, timeout.Token);
            if (job?.Progress.Status == expectedStatus)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), timeout.Token);
        }

        throw new TimeoutException($"Job {jobId} did not reach {expectedStatus}.");
    }

    private sealed class CompletingExecutor(JobId failingJobId, JobId succeedingJobId) : IJobStageExecutor
    {
        private readonly TaskCompletionSource succeedingJobCompleted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SucceedingJobCompleted => succeedingJobCompleted.Task;

        public Task<StageExecutionResult> ExecuteAsync(
            JobCreationRecord job,
            CancellationToken cancellationToken)
        {
            if (job.JobId == failingJobId)
            {
                throw new InvalidOperationException("provider payload failed");
            }

            Assert.Equal(succeedingJobId, job.JobId);
            succeedingJobCompleted.TrySetResult();
            return Task.FromResult(StageExecutionResult.Success());
        }
    }
}
