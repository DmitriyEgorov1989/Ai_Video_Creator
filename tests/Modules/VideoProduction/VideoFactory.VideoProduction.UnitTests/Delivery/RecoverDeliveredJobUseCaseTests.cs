using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;

namespace VideoFactory.VideoProduction.UnitTests.Delivery;

public sealed class RecoverDeliveredJobUseCaseTests
{
    [Theory]
    [InlineData(JobStatus.Failed, ProductionStage.Analysis)]
    [InlineData(JobStatus.Cancelled, ProductionStage.Delivery)]
    [InlineData(JobStatus.Running, ProductionStage.Delivery)]
    public async Task OtherStatesCannotBeRecovered(JobStatus status, ProductionStage stage)
    {
        using Fixture fixture = new();
        fixture.Confirm();
        fixture.State.Job = fixture.Job with { Progress = JobProgress.Restore(status, stage, ProductionMode.Fast, ProductionMode.Fast, null) };
        DeliveryRecoveryResult result = await new RecoverDeliveredJobUseCase(fixture.State, fixture.Artifacts,
            fixture.Receipts).ExecuteAsync(fixture.Job.JobId, CancellationToken.None);
        Assert.Equal("delivery.recovery_state_invalid", result.ErrorCode);
        Assert.Equal(0, fixture.State.Transitions);
    }

    [Fact]
    public async Task ChangedFinalBytesCannotBeRecovered()
    {
        using Fixture fixture = new();
        fixture.Confirm();
        File.WriteAllBytes(fixture.Path, [3, 2, 1]);
        DeliveryRecoveryResult result = await new RecoverDeliveredJobUseCase(fixture.State, fixture.Artifacts,
            fixture.Receipts).ExecuteAsync(fixture.Job.JobId, CancellationToken.None);
        Assert.Equal("delivery.confirmation_mismatch", result.ErrorCode);
        Assert.Equal(0, fixture.State.Transitions);
    }

    [Fact]
    public async Task RepeatedRecoveryIsIdempotent()
    {
        using Fixture fixture = new();
        fixture.Confirm();
        RecoverDeliveredJobUseCase useCase = new(fixture.State, fixture.Artifacts, fixture.Receipts);
        await useCase.ExecuteAsync(fixture.Job.JobId, CancellationToken.None);

        DeliveryRecoveryResult repeated = await useCase.ExecuteAsync(fixture.Job.JobId, CancellationToken.None);

        Assert.Null(repeated.ErrorCode);
        Assert.Equal(JobStatus.Completed, fixture.State.Job.Progress.Status);
        Assert.Equal(1, fixture.State.Transitions);
    }

    [Fact]
    public async Task UncertainIntentBlocksRecoveryEvenWithSuccessfulReceipt()
    {
        using Fixture fixture = new();
        fixture.Confirm();
        fixture.Receipts.Uncertain = true;

        DeliveryRecoveryResult result = await new RecoverDeliveredJobUseCase(fixture.State, fixture.Artifacts,
            fixture.Receipts).ExecuteAsync(fixture.Job.JobId, CancellationToken.None);

        Assert.Equal("delivery.unknown_result", result.ErrorCode);
        Assert.Equal(0, fixture.State.Transitions);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("size")]
    [InlineData("job")]
    [InlineData("variant")]
    [InlineData("artifact")]
    [InlineData("recipient")]
    [InlineData("status")]
    [InlineData("message")]
    public async Task MismatchedReceiptCannotCompleteJob(string mismatch)
    {
        using Fixture fixture = new();
        fixture.Confirm();
        DeliveryReceipt receipt = fixture.Receipts.Receipt!;
        fixture.Receipts.Receipt = mismatch switch
        {
            "hash" => receipt with { UploadedSha256 = new string('a', 64) },
            "size" => receipt with { UploadedSizeBytes = 4 },
            "job" => receipt with { JobId = JobId.New() },
            "variant" => receipt with { VariantId = VariantId.New() },
            "artifact" => receipt with { ArtifactId = ArtifactId.New() },
            "recipient" => receipt with { RecipientId = 999 },
            "status" => receipt with { Status = "failed" },
            _ => receipt with { RemoteMessageId = null }
        };

        DeliveryRecoveryResult result = await new RecoverDeliveredJobUseCase(fixture.State, fixture.Artifacts,
            fixture.Receipts).ExecuteAsync(fixture.Job.JobId, CancellationToken.None);

        Assert.Equal("delivery.confirmation_mismatch", result.ErrorCode);
        Assert.Equal(JobStatus.Failed, fixture.State.Job.Progress.Status);
        Assert.Equal(0, fixture.State.Transitions);
    }

    [Fact]
    public async Task MatchingReceiptCompletesFailedDelivery()
    {
        using Fixture fixture = new();
        fixture.Confirm();

        DeliveryRecoveryResult result = await new RecoverDeliveredJobUseCase(
            fixture.State, fixture.Artifacts, fixture.Receipts).ExecuteAsync(fixture.Job.JobId, CancellationToken.None);

        Assert.Equal(JobStatus.Completed, fixture.State.Job.Progress.Status);
        Assert.Equal(ProductionStage.Delivery, fixture.State.Job.Progress.Stage);
        Assert.Null(result.ErrorCode);
        Assert.Equal(1, fixture.State.Transitions);
    }

    [Fact]
    public async Task MissingConfirmedReceiptLeavesFailedJobUnchanged()
    {
        using Fixture fixture = new();
        RecoverDeliveredJobUseCase useCase = new(fixture.State, fixture.Artifacts, fixture.Receipts);

        DeliveryRecoveryResult result = await useCase.ExecuteAsync(fixture.Job.JobId, CancellationToken.None);

        Assert.Equal(DeliveryRecoveryStatus.Rejected, result.Status);
        Assert.Equal("delivery.confirmation_missing", result.ErrorCode);
        Assert.Equal(JobStatus.Failed, fixture.State.Job.Progress.Status);
        Assert.Equal(0, fixture.State.Transitions);
    }

    private sealed class Fixture : IDisposable
    {
        public const string Hash = "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81";
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public JobCreationRecord Job { get; } = new(
            JobId.New(), VariantId.New(),
            new JobRequest(ArtifactId.New(), "comment", ProductionMode.Fast, new ProductionSettings(null, true, false)),
            JobProgress.Restore(JobStatus.Failed, ProductionStage.Delivery, ProductionMode.Fast, ProductionMode.Fast, null), null)
        { TelegramUserId = 123456 };
        public StateStore State { get; }
        public ArtifactSource Artifacts { get; }
        public ReceiptStore Receipts { get; } = new();
        public Fixture()
        {
            File.WriteAllBytes(Path, [1, 2, 3]);
            State = new(Job);
            Artifacts = new(new(ArtifactId.New(), Path));
        }
        public void Confirm() => Receipts.Receipt = new(Guid.NewGuid(), Job.JobId, Job.VariantId,
            Artifacts.Artifact.ArtifactId, 123456, "42", "succeeded", null, null, Hash, 3);
        public void Dispose() => File.Delete(Path);
    }

    private sealed class StateStore(JobCreationRecord job) : IJobStateStore
    {
        public JobCreationRecord Job { get; set; } = job;
        public int Transitions { get; private set; }
        public Task<JobCreationRecord?> GetAsync(JobId jobId, CancellationToken token) => Task.FromResult<JobCreationRecord?>(Job);
        public Task<JobStateTransitionResult> TryTransitionAsync(JobId jobId, JobStatus expected, ProductionStage stage,
            JobProgress next, CancellationToken token)
        {
            Transitions++;
            Job = Job with { Progress = next };
            return Task.FromResult<JobStateTransitionResult>(new JobStateTransitionResult.Applied(Job));
        }
    }

    private sealed class ArtifactSource(RepeatDeliveryArtifact artifact) : IRepeatDeliveryArtifactSource
    {
        public RepeatDeliveryArtifact Artifact { get; } = artifact;
        public Task<RepeatDeliveryArtifactResult> GetVerifiedAsync(JobCreationRecord job, CancellationToken token) =>
            Task.FromResult<RepeatDeliveryArtifactResult>(new RepeatDeliveryArtifactResult.Succeeded(Artifact));
    }

    private sealed class ReceiptStore : IDeliveryReceiptStore
    {
        public DeliveryReceipt? Receipt { get; set; }
        public bool Uncertain { get; set; }
        public Task<DeliveryReceipt?> FindConfirmedAsync(JobId job, VariantId variant, ArtifactId artifact, long recipient,
            CancellationToken token) => Task.FromResult(Receipt);
        public Task<DeliveryIntentStart> TryStartAsync(DeliveryIntent intent, CancellationToken token) => throw new NotSupportedException();
        public Task<DeliveryIntentStart> TryStartRepeatAsync(DeliveryIntent intent, CancellationToken token) => throw new NotSupportedException();
        public Task CompleteAsync(DeliveryReceipt receipt, CancellationToken token) => throw new NotSupportedException();
        public Task AppendAsync(DeliveryReceipt receipt, CancellationToken token) => throw new NotSupportedException();
        public Task<DeliveryReconciliationResult> ReconcileAsync(DeliveryReconciliation value, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> HasSucceededAsync(JobId job, VariantId variant, ArtifactId artifact, long recipient, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> HasUncertainAsync(JobId job, VariantId variant, ArtifactId artifact, long recipient, CancellationToken token) => Task.FromResult(Uncertain);
    }
}
