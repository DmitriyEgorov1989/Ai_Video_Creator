using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.Stages;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Pipeline;
using VideoFactory.VideoProduction.Infrastructure.Planning;
using VideoFactory.VideoProduction.Infrastructure.Queue;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Planning;

public sealed class PlanningStageExecutorTests
{
    [Fact]
    public async Task ResumeCritiqueContinuesToVerificationWithoutRenderingOrPlanningAgain()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.ProcessAsync();
        var job = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        var critique = job.Progress.CompleteRendering();
        await fixture.State.TryTransitionAsync(job.JobId, job.Progress.Status, job.Progress.Stage, critique.Fail(), CancellationToken.None);
        SqliteStageAttemptStore attempts = new(fixture.ConnectionString);
        Guid attemptId = Guid.NewGuid();
        await attempts.AppendAsync(new StageAttemptRecord(attemptId, job.JobId, job.VariantId,
            ProductionStage.Critique, 1, StageAttemptStatus.Permanent, "analysis.mimic_output_invalid", "Invalid duration",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(RenderResumeStatus.Rejected,
            (await new ResumeRenderingUseCase(fixture.State, fixture.Revisions, attempts)
                .ExecuteAsync(job.JobId, attemptId, CancellationToken.None)).Status);
        ResumeRenderingUseCase resume = new(fixture.State, fixture.Revisions, attempts, ProductionStage.Critique);

        var result = await resume.ExecuteAsync(job.JobId, attemptId, CancellationToken.None);

        Assert.Equal(RenderResumeStatus.Resumed, result.Status);
        Assert.Equal(RenderResumeStatus.AlreadyRunning,
            (await resume.ExecuteAsync(job.JobId, attemptId, CancellationToken.None)).Status);
        ResumedRenderExecutor executor = new(true, ProductionStage.Critique);
        SequentialJobProcessor restarted = new(new SqliteJobWorkQueue(fixture.ConnectionString),
            new SqliteJobStateStore(fixture.ConnectionString), attempts, executor);
        Assert.True(await restarted.ProcessNextAsync("restarted-critic", TimeSpan.FromTicks(1),
            TimeSpan.FromHours(1), 3, CancellationToken.None));
        var restored = (await fixture.State.GetAsync(job.JobId, CancellationToken.None))!;
        Assert.Equal(ProductionStage.Verification, restored.Progress.Stage);
        Assert.Equal(JobStatus.Running, restored.Progress.Status);
        Assert.Equal(job.CurrentApprovedEditPlanRevisionId, restored.CurrentApprovedEditPlanRevisionId);
        Assert.Equal(1, executor.Calls);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        Assert.Null(await attempts.GetLatestAsync(job.JobId, ProductionStage.Rendering, CancellationToken.None));
        Assert.Equal(2, (await attempts.GetLatestAsync(job.JobId, ProductionStage.Critique, CancellationToken.None))!.AttemptNumber);
    }

    [Fact]
    public async Task ResumeRenderingPreservesApprovedPlanAndFailedAttemptAcrossRestart()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.ProcessAsync();
        JobCreationRecord job = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        SqliteStageAttemptStore attempts = new(fixture.ConnectionString);
        Guid failedAttempt = await fixture.FailRenderingAsync();
        ResumeRenderingUseCase useCase = new(new SqliteJobStateStore(fixture.ConnectionString),
            new SqliteEditPlanRevisionStore(fixture.ConnectionString), attempts);

        RenderResumeResult result = await useCase.ExecuteAsync(job.JobId, failedAttempt, CancellationToken.None);

        Assert.Equal(RenderResumeStatus.Resumed, result.Status);
        JobCreationRecord restored = (await new SqliteJobStateStore(fixture.ConnectionString).GetAsync(job.JobId, CancellationToken.None))!;
        Assert.Equal(JobStatus.Running, restored.Progress.Status);
        Assert.Equal(ProductionStage.Rendering, restored.Progress.Stage);
        Assert.Equal(job.CurrentApprovedEditPlanRevisionId, restored.CurrentApprovedEditPlanRevisionId);
        Assert.Equal(failedAttempt, (await attempts.GetLatestAsync(job.JobId, ProductionStage.Rendering, CancellationToken.None))!.AttemptId);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        Assert.Equal(RenderResumeStatus.AlreadyRunning,
            (await useCase.ExecuteAsync(job.JobId, failedAttempt, CancellationToken.None)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumedRenderingAddsOneAttemptWithoutRepeatingPlanningOrResettingRetryBudget(bool succeeds)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.ProcessAsync();
        Guid failedAttempt = await fixture.FailRenderingAsync();
        SqliteStageAttemptStore attempts = new(fixture.ConnectionString);
        ResumeRenderingUseCase useCase = new(fixture.State, fixture.Revisions, attempts);
        Assert.Equal(RenderResumeStatus.Resumed,
            (await useCase.ExecuteAsync(fixture.Job.JobId, failedAttempt, CancellationToken.None)).Status);
        ResumedRenderExecutor render = new(succeeds);
        SequentialJobProcessor restarted = new(new SqliteJobWorkQueue(fixture.ConnectionString),
            new SqliteJobStateStore(fixture.ConnectionString), attempts, render);

        Assert.True(await restarted.ProcessNextAsync("restarted-worker", TimeSpan.FromTicks(1),
            TimeSpan.FromHours(1), 3, CancellationToken.None));

        var current = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        var latest = (await attempts.GetLatestAsync(fixture.Job.JobId, ProductionStage.Rendering, CancellationToken.None))!;
        Assert.Equal(4, latest.AttemptNumber);
        Assert.Equal(succeeds ? StageAttemptStatus.Completed : StageAttemptStatus.Permanent, latest.Status);
        Assert.Equal(succeeds ? JobStatus.Running : JobStatus.Failed, current.Progress.Status);
        Assert.Equal(succeeds ? ProductionStage.Critique : ProductionStage.Rendering, current.Progress.Stage);
        Assert.Equal(1, render.Calls);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        Assert.Equal(RenderResumeStatus.Rejected,
            (await useCase.ExecuteAsync(fixture.Job.JobId, failedAttempt, CancellationToken.None)).Status);
    }

    [Theory]
    [InlineData("missing-job", "render.resume_job_missing")]
    [InlineData("empty-attempt", "render.resume_attempt_required")]
    [InlineData("stale-attempt", "render.resume_attempt_mismatch")]
    [InlineData("missing-plan", "render.resume_plan_missing")]
    [InlineData("corrupt-hash", "render.resume_plan_mismatch")]
    [InlineData("other-job-plan", "render.resume_plan_mismatch")]
    [InlineData("other-variant-plan", "render.resume_plan_mismatch")]
    public async Task ResumeRenderingRejectsInvalidEvidenceWithoutChangingFailedJob(string scenario, string expected)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.ProcessAsync();
        Guid attemptId = await fixture.FailRenderingAsync();
        EditPlanRevisionStore plans = new(fixture.Revisions, revision => scenario switch
        {
            "missing-plan" => null,
            "corrupt-hash" => revision! with { PlanHash = new string('0', 64) },
            "other-job-plan" => revision! with { JobId = JobId.New() },
            "other-variant-plan" => revision! with { VariantId = VariantId.New() },
            _ => revision
        });
        ResumeRenderingUseCase useCase = new(fixture.State, plans, new SqliteStageAttemptStore(fixture.ConnectionString));

        RenderResumeResult result = await useCase.ExecuteAsync(
            scenario == "missing-job" ? JobId.New() : fixture.Job.JobId,
            scenario == "empty-attempt" ? Guid.Empty : scenario == "stale-attempt" ? Guid.NewGuid() : attemptId,
            CancellationToken.None);

        Assert.Equal(RenderResumeStatus.Rejected, result.Status);
        Assert.Equal(expected, result.ErrorCode);
        Assert.Equal(JobStatus.Failed, (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!.Progress.Status);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
    }

    [Theory]
    [InlineData(JobStatus.Failed, ProductionStage.Planning)]
    [InlineData(JobStatus.Failed, ProductionStage.Delivery)]
    [InlineData(JobStatus.Cancelled, ProductionStage.Rendering)]
    [InlineData(JobStatus.Completed, ProductionStage.Delivery)]
    public async Task ResumeRenderingRejectsOtherStagesAndTerminalStates(JobStatus status, ProductionStage stage)
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        var current = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        await fixture.State.TryTransitionAsync(current.JobId, current.Progress.Status, current.Progress.Stage,
            JobProgress.Restore(status, stage, ProductionMode.Fast, ProductionMode.Fast, null), CancellationToken.None);
        ResumeRenderingUseCase useCase = new(fixture.State, fixture.Revisions, new SqliteStageAttemptStore(fixture.ConnectionString));

        var result = await useCase.ExecuteAsync(current.JobId, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal("render.resume_state_invalid", result.ErrorCode);
        Assert.Equal(status, (await fixture.State.GetAsync(current.JobId, CancellationToken.None))!.Progress.Status);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ResumeRenderingRequiresAnApprovedRevisionPointer()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        Guid attempt = await fixture.FailRenderingAsync();
        ResumeRenderingUseCase useCase = new(fixture.State, fixture.Revisions, new SqliteStageAttemptStore(fixture.ConnectionString));

        var result = await useCase.ExecuteAsync(fixture.Job.JobId, attempt, CancellationToken.None);

        Assert.Equal("render.resume_plan_missing", result.ErrorCode);
        Assert.Equal(JobStatus.Failed, (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!.Progress.Status);
    }

    [Fact]
    public async Task ResumeRenderingRejectsAttemptChangedDuringPlanVerification()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        await fixture.ProcessAsync();
        Guid attemptId = await fixture.FailRenderingAsync();
        SqliteStageAttemptStore attempts = new(fixture.ConnectionString);
        EditPlanRevisionStore plans = new(fixture.Revisions, beforeReturn: () => attempts.AppendAsync(
            new StageAttemptRecord(Guid.NewGuid(), fixture.Job.JobId, fixture.Job.VariantId,
                ProductionStage.Rendering, 4, StageAttemptStatus.Permanent, "new-failure", "New failure",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), CancellationToken.None));

        var result = await new ResumeRenderingUseCase(fixture.State, plans, attempts)
            .ExecuteAsync(fixture.Job.JobId, attemptId, CancellationToken.None);

        Assert.Equal(RenderResumeStatus.Rejected, result.Status);
        Assert.Equal("render.resume_conflict", result.ErrorCode);
        Assert.Equal(JobStatus.Failed, (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!.Progress.Status);
    }

    [Fact]
    public async Task SequentialProcessorCreatesApprovedPlanAndRepeatDoesNotCallProvider()
    {
        await using Fixture fixture = await Fixture.CreateAsync();

        Assert.True(await fixture.ProcessAsync());

        JobCreationRecord firstState = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        StageAttemptRecord planningAttempt = (await new SqliteStageAttemptStore(fixture.ConnectionString)
            .GetLatestAsync(fixture.Job.JobId, ProductionStage.Planning, CancellationToken.None))!;
        Assert.True(firstState.Progress.Stage == ProductionStage.Rendering, planningAttempt.ErrorMessage);
        Assert.Equal("planning.created", planningAttempt.ErrorCode);
        EditPlanRevision? revision = await fixture.Revisions.FindApprovedAsync(
            fixture.Job.JobId,
            fixture.Job.VariantId,
            CancellationToken.None);
        Assert.NotNull(revision);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        PlanningCostLedger ledger = await new SqlitePlanningAttemptStore(fixture.ConnectionString)
            .GetLedgerAsync(fixture.Job.JobId, fixture.Job.VariantId, CancellationToken.None);
        Assert.Equal(PlanningCostLedgerState.Known, ledger.State);
        Assert.Equal(0.01m, ledger.ActualCostUsd);

        JobCreationRecord planningState = firstState with
        {
            Progress = JobProgress.Restore(
                JobStatus.Running,
                ProductionStage.Planning,
                ProductionMode.Fast,
                ProductionMode.Fast,
                null)
        };
        StageExecutionResult repeat = await fixture.Executor.ExecuteAsync(planningState, CancellationToken.None);

        Assert.Equal(StageExecutionKind.Completed, repeat.Kind);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        EditPlanRevision repeatedRevision = (await fixture.Revisions.FindApprovedAsync(
            fixture.Job.JobId,
            fixture.Job.VariantId,
            CancellationToken.None))!;
        Assert.Equal(revision.RevisionId, repeatedRevision.RevisionId);
        Assert.Equal(revision.PlanHash, repeatedRevision.PlanHash);
    }

    [Fact]
    public async Task CostLimitLeavesJobWaitingWithoutCallingProvider()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        fixture.Provider.EstimatedCostUsd = 0.08m;

        Assert.True(await fixture.ProcessAsync());

        JobCreationRecord state = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        Assert.Equal(JobStatus.AwaitingConfirmation, state.Progress.Status);
        Assert.Equal(ProductionStage.Planning, state.Progress.Stage);
        Assert.Equal(ConfirmationKind.CostApproval, state.Progress.PendingConfirmation);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task TypedTransientProviderFailureLeavesPlanningRetryableWithoutRepair()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        fixture.Provider.ReturnTransientFailure = true;

        Assert.True(await fixture.ProcessAsync());

        JobCreationRecord state = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        StageAttemptRecord stageAttempt = (await new SqliteStageAttemptStore(fixture.ConnectionString)
            .GetLatestAsync(fixture.Job.JobId, ProductionStage.Planning, CancellationToken.None))!;
        EditPlanRevision? revision = await fixture.Revisions.FindApprovedAsync(
            fixture.Job.JobId,
            fixture.Job.VariantId,
            CancellationToken.None);
        Assert.Equal(JobStatus.Running, state.Progress.Status);
        Assert.Equal(ProductionStage.Planning, state.Progress.Stage);
        Assert.Equal(StageAttemptStatus.Retryable, stageAttempt.Status);
        Assert.Equal("HttpRequestException", stageAttempt.ErrorCode);
        Assert.Null(revision);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task RestartAfterUnexpectedProviderFailureDoesNotRepeatPaidCall()
    {
        await using Fixture fixture = await Fixture.CreateAsync();
        fixture.Provider.ThrowUnexpectedFailure = true;
        JobCreationRecord planning = (await fixture.State.GetAsync(
            fixture.Job.JobId,
            CancellationToken.None))!;

        StageExecutionResult failed = await fixture.Executor.ExecuteAsync(planning, CancellationToken.None);
        fixture.RestartExecutor();
        StageExecutionResult resumed = await fixture.Executor.ExecuteAsync(planning, CancellationToken.None);

        Assert.Equal(StageExecutionKind.Permanent, failed.Kind);
        Assert.Equal("planning.input_invalid", failed.ErrorCode);
        Assert.Equal(StageExecutionKind.Permanent, resumed.Kind);
        Assert.Equal("planning.cost_unknown", resumed.ErrorCode);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        PlanningCostLedger ledger = await new SqlitePlanningAttemptStore(fixture.ConnectionString)
            .GetLedgerAsync(fixture.Job.JobId, fixture.Job.VariantId, CancellationToken.None);
        Assert.Equal(PlanningCostLedgerState.Unknown, ledger.State);
    }

    [Fact]
    public async Task MultiSourceAnalysisCreatesApprovedV3Plan()
    {
        await using Fixture fixture = await Fixture.CreateAsync(multiSource: true);

        Assert.True(await fixture.ProcessAsync());

        JobCreationRecord state = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
        Assert.Equal(ProductionStage.Rendering, state.Progress.Stage);
        EditPlanRevision revision = (await fixture.Revisions.FindApprovedAsync(
            fixture.Job.JobId,
            fixture.Job.VariantId,
            CancellationToken.None))!;
        Assert.Equal(3, revision.Plan.SchemaVersion);
        Assert.Equal(2, revision.Plan.Sources.Length);
        Assert.Equal(2, revision.Plan.Video.Clips.Select(clip => clip.Mapping.MasterAssetId).Distinct().Count());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"planning-stage-{Guid.NewGuid():N}");
        public string ConnectionString => $"Data Source={Path.Combine(Root, "jobs.db")};Pooling=False";
        public SqliteArtifactStore Artifacts { get; private set; } = null!;
        public SqliteJobStateStore State { get; private set; } = null!;
        public SqliteEditPlanRevisionStore Revisions { get; private set; } = null!;
        public CreateJobResult.Succeeded Job { get; private set; } = null!;
        public TestProvider Provider { get; private set; } = null!;
        public PlanningStageExecutor Executor { get; private set; } = null!;

        public static async Task<Fixture> CreateAsync(bool multiSource = false)
        {
            Fixture fixture = new();
            Directory.CreateDirectory(fixture.Root);
            await new SqliteMigrationRunner(fixture.ConnectionString).InitializeAsync(CancellationToken.None);
            fixture.Artifacts = new SqliteArtifactStore(fixture.ConnectionString);
            fixture.State = new SqliteJobStateStore(fixture.ConnectionString);
            fixture.Revisions = new SqliteEditPlanRevisionStore(fixture.ConnectionString);

            ArtifactId originalId = ArtifactId.New();
            ArtifactId masterId = ArtifactId.New();
            ArtifactId secondOriginalId = ArtifactId.New();
            ArtifactId secondMasterId = ArtifactId.New();
            string sourcePath = Path.Combine(fixture.Root, "source.mp4");
            await File.WriteAllBytesAsync(sourcePath, [1, 2, 3]);
            MediaMetadata metadata = new(
                "mp4",
                6_000_000,
                [new VideoStreamMetadata(0, "h264", 640, 360, new FrameRate(30, 1), false, 0)],
                [new AudioStreamMetadata(1, "aac", 48_000, 2)]);
            fixture.Artifacts.RegisterAsync(new ArtifactRecord(
                originalId,
                "OriginalVideo",
                "source.mp4",
                Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(sourcePath))),
                3,
                JsonSerializer.Serialize(new { mediaMetadata = metadata, originalMetadata = metadata }, JsonOptions),
                null,
                "test"), CancellationToken.None).GetAwaiter().GetResult();
            if (multiSource)
            {
                string secondSourcePath = Path.Combine(fixture.Root, "source-2.mp4");
                await File.WriteAllBytesAsync(secondSourcePath, [4, 5, 6]);
                await fixture.Artifacts.RegisterAsync(new ArtifactRecord(
                    secondOriginalId,
                    "OriginalVideo",
                    "source-2.mp4",
                    Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(secondSourcePath))),
                    3,
                    JsonSerializer.Serialize(new { mediaMetadata = metadata, originalMetadata = metadata }, JsonOptions),
                    null,
                    "test"), CancellationToken.None);
            }

            fixture.Job = Assert.IsType<CreateJobResult.Succeeded>(await new CreateJobUseCase(
                new SqliteJobCreationStore(fixture.ConnectionString)).ExecuteAsync(
                    new CreateJobCommand(
                        multiSource ? [originalId, secondOriginalId] : [originalId],
                        "Сделай коротко",
                        new ProductionSettings(null, false, false))));

            ArtifactRecord master = new(
                masterId,
                "master-video",
                $"data/jobs/{fixture.Job.JobId}/normalized/master.mp4",
                "master-hash",
                3,
                JsonSerializer.Serialize(new { mediaMetadata = metadata, originalMetadata = metadata }, JsonOptions),
                originalId,
                "test",
                fixture.Job.JobId);
            await fixture.Artifacts.RegisterAsync(master, CancellationToken.None);
            if (multiSource)
            {
                await fixture.Artifacts.RegisterAsync(new ArtifactRecord(
                    secondMasterId,
                    "master-video",
                    $"data/jobs/{fixture.Job.JobId}/normalized/master-2.mp4",
                    "master-2-hash",
                    3,
                    JsonSerializer.Serialize(new { mediaMetadata = metadata, originalMetadata = metadata }, JsonOptions),
                    secondOriginalId,
                    "test",
                    fixture.Job.JobId), CancellationToken.None);
            }

            SegmentId segmentId = SegmentId.New();
            SegmentId secondSegmentId = SegmentId.New();
            AnalysisResult analysis = new(
                1,
                RevisionId.New(),
                originalId,
                masterId,
                [],
                [],
                [new Scene(new MasterRange(0, 3_000_000))],
                [new AllowedSegment(segmentId, new SourceMapping(
                    originalId,
                    new OriginalRange(0, 3_000_000),
                    masterId,
                    new MasterRange(0, 3_000_000)))]);
            object storedAnalysis = multiSource
                ? new MultiSourceAnalysisResult(
                    3,
                    analysis.RevisionId,
                    [
                        new AnalysisSource(originalId, masterId, [], [], [new Scene(new MasterRange(0, 3_000_000))], AnalysisFeatureSet.Empty),
                        new AnalysisSource(secondOriginalId, secondMasterId, [], [], [new Scene(new MasterRange(0, 3_000_000))], AnalysisFeatureSet.Empty)
                    ],
                    [
                        analysis.AllowedSegments[0] with { IsApproved = true },
                        new AllowedSegment(secondSegmentId, new SourceMapping(
                            secondOriginalId,
                            new OriginalRange(0, 3_000_000),
                            secondMasterId,
                            new MasterRange(0, 3_000_000))) { IsApproved = true }
                    ])
                : analysis;
            string analysisPath = Path.Combine(fixture.Root, $"data/jobs/{fixture.Job.JobId}/analysis/result.json");
            Directory.CreateDirectory(Path.GetDirectoryName(analysisPath)!);
            await File.WriteAllTextAsync(analysisPath, JsonSerializer.Serialize(storedAnalysis, JsonOptions));
            byte[] analysisBytes = await File.ReadAllBytesAsync(analysisPath);
            await fixture.Artifacts.RegisterAsync(new ArtifactRecord(
                ArtifactId.New(),
                "analysis-result",
                Path.GetRelativePath(fixture.Root, analysisPath).Replace(Path.DirectorySeparatorChar, '/'),
                Convert.ToHexStringLower(SHA256.HashData(analysisBytes)),
                analysisBytes.Length,
                JsonSerializer.Serialize(new { schemaVersion = multiSource ? 3 : 1, analysis.RevisionId }, JsonOptions),
                multiSource ? null : masterId,
                multiSource ? "analysis-v3" : "analysis-v1",
                fixture.Job.JobId), CancellationToken.None);

            JobCreationRecord current = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
            await fixture.State.TryTransitionAsync(current.JobId, current.Progress.Status, current.Progress.Stage,
                current.Progress.Start(), CancellationToken.None);
            current = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
            await fixture.State.TryTransitionAsync(current.JobId, current.Progress.Status, current.Progress.Stage,
                current.Progress.CompletePreparation(), CancellationToken.None);
            current = (await fixture.State.GetAsync(fixture.Job.JobId, CancellationToken.None))!;
            await fixture.State.TryTransitionAsync(current.JobId, current.Progress.Status, current.Progress.Stage,
                current.Progress.CompleteAnalysis(), CancellationToken.None);

            fixture.Provider = new TestProvider(multiSource ? [segmentId, secondSegmentId] : [segmentId]);
            EditPlanRevisionStore revisionStore = new(fixture.Revisions);
            fixture.Executor = fixture.CreateExecutor(revisionStore);
            return fixture;
        }

        public void RestartExecutor() => Executor = CreateExecutor(new EditPlanRevisionStore(Revisions));

        public async Task<Guid> FailRenderingAsync()
        {
            var job = (await State.GetAsync(Job.JobId, CancellationToken.None))!;
            SqliteStageAttemptStore attempts = new(ConnectionString);
            Guid last = Guid.Empty;
            for (int number = 1; number <= 3; number++)
            {
                last = Guid.NewGuid();
                await attempts.AppendAsync(new StageAttemptRecord(last, job.JobId, job.VariantId,
                    ProductionStage.Rendering, number, number == 3 ? StageAttemptStatus.Permanent : StageAttemptStatus.Retryable,
                    "host_error", "render failed", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), CancellationToken.None);
            }
            await State.TryTransitionAsync(job.JobId, job.Progress.Status, job.Progress.Stage,
                JobProgress.Restore(JobStatus.Failed, ProductionStage.Rendering, ProductionMode.Fast, ProductionMode.Fast, null), CancellationToken.None);
            return last;
        }

        private PlanningStageExecutor CreateExecutor(IEditPlanRevisionStore revisionStore) => new(
            new EditPlanPlanner(
                Provider,
                new PlanningCostPolicy(new PlanningCostPolicyOptions(0.05m)),
                revisionStore,
                new SqlitePlanningAttemptStore(ConnectionString)),
            Artifacts,
            Root,
            0.05m);

        public async Task<bool> ProcessAsync()
        {
            ProductionStageExecutor router = new(
                new UnexpectedStageExecutor(),
                new UnexpectedStageExecutor(),
                Executor,
                new UnexpectedStageExecutor(),
                new UnexpectedStageExecutor(),
                new UnexpectedStageExecutor(),
                new UnexpectedStageExecutor());
            SequentialJobProcessor processor = new(
                new SqliteJobWorkQueue(ConnectionString),
                State,
                new SqliteStageAttemptStore(ConnectionString),
                router);
            return await processor.ProcessNextAsync("test-worker", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), 3, CancellationToken.None);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestProvider(ImmutableArray<SegmentId> segmentIds) : IEditPlanProvider
    {
        public int CreatePlanCount { get; private set; }
        public decimal EstimatedCostUsd { get; set; } = 0.01m;
        public bool ReturnTransientFailure { get; set; }
        public bool ThrowUnexpectedFailure { get; set; }

        public Task<PlanningCostEstimate> EstimateCostAsync(ProviderPlanningRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new PlanningCostEstimate(EstimatedCostUsd, "test", "test"));

        public Task<ProviderPlanResult> CreatePlanAsync(ProviderPlanningRequest request, CancellationToken cancellationToken)
        {
            CreatePlanCount++;
            if (ThrowUnexpectedFailure)
            {
                throw new InvalidOperationException("simulated adapter mapping failure");
            }
            if (ReturnTransientFailure)
            {
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.TransientFailure(
                    "planning.provider_transient",
                    "temporary provider failure",
                    System.Net.HttpStatusCode.ServiceUnavailable));
            }

            ProviderPlanResponse response = new(
                1,
                7,
                [.. segmentIds.Select((segmentId, index) => new ProviderVideoClip(
                    segmentId,
                    new OutputRange(index * 90, (index + 1) * 90),
                    CropPreset.CenterCrop))],
                ImmutableArray<ProviderCaption>.Empty,
                0.01m);
            return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(response));
        }
    }

    private sealed class EditPlanRevisionStore(IEditPlanRevisionStore inner,
        Func<EditPlanRevision?, EditPlanRevision?>? transform = null, Func<Task>? beforeReturn = null) : IEditPlanRevisionStore
    {
        public Task<EditPlanRevision?> FindApprovedAsync(JobId jobId, VariantId variantId, CancellationToken cancellationToken) => inner.FindApprovedAsync(jobId, variantId, cancellationToken);
        public async Task<EditPlanRevision?> GetAsync(RevisionId revisionId, CancellationToken cancellationToken)
        {
            var revision = await inner.GetAsync(revisionId, cancellationToken);
            if (beforeReturn is not null) await beforeReturn();
            return transform is null ? revision : transform(revision);
        }
        public Task<EditPlanRevision?> FindAsync(JobId jobId, VariantId variantId, string planHash, CancellationToken cancellationToken) => inner.FindAsync(jobId, variantId, planHash, cancellationToken);
        public Task<EditPlanRevision> SaveAsync(EditPlan plan, string planHash, decimal actualCostUsd, CancellationToken cancellationToken) => inner.SaveAsync(plan, planHash, actualCostUsd, cancellationToken);
        public Task<EditPlanRevision> CompletePlanningAsync(
            EditPlan plan, string planHash, decimal actualCostUsd,
            ReelsPresentationPlan? presentation, EditPlanAudit? audit,
            PlanningAttemptRecord completedAttempt, CancellationToken cancellationToken) =>
            inner.CompletePlanningAsync(
                plan, planHash, actualCostUsd, presentation, audit, completedAttempt, cancellationToken);
    }

    private sealed class UnexpectedStageExecutor : IJobStageExecutor
    {
        public Task<StageExecutionResult> ExecuteAsync(JobCreationRecord job, CancellationToken cancellationToken) =>
            throw new InvalidOperationException($"Unexpected stage: {job.Progress.Stage}");
    }

    private sealed class ResumedRenderExecutor(bool succeeds, ProductionStage stage = ProductionStage.Rendering) : IJobStageExecutor
    {
        public int Calls { get; private set; }
        public Task<StageExecutionResult> ExecuteAsync(JobCreationRecord job, CancellationToken token)
        {
            Assert.Equal(stage, job.Progress.Stage);
            Calls++;
            return Task.FromResult(succeeds ? StageExecutionResult.Success() : StageExecutionResult.Retryable("test.render", "Still failing."));
        }
    }
}
