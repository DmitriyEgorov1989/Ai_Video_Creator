using System.Collections.Immutable;
using System.Net;
using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.UnitTests.Fixtures;

namespace VideoFactory.VideoProduction.UnitTests.Planning;

public sealed class EditPlanPlannerTests
{
    [Fact]
    public async Task MultiSourceAnalysisCreatesV3PlanWithDeclaredSources()
    {
        ValidPlanFixture source = ValidPlanFixture.Create();
        AllowedSegment first = source.Analysis.AllowedSegments[0] with { IsApproved = true };
        AllowedSegment legacySecond = source.Analysis.AllowedSegments[1] with { IsApproved = true };
        ArtifactId secondOriginalId = ArtifactId.New();
        ArtifactId secondMasterId = ArtifactId.New();
        AllowedSegment second = legacySecond with
        {
            Mapping = new SourceMapping(
                secondOriginalId,
                new OriginalRange(0, 3_000_000),
                secondMasterId,
                new MasterRange(0, 3_000_000))
        };
        AnalysisResult compatibilityAnalysis = source.Analysis with { AllowedSegments = [first, second] };
        MultiSourceAnalysisResult multiSourceAnalysis = new(
            3,
            source.Analysis.RevisionId,
            [
                new AnalysisSource(source.Analysis.OriginalAssetId, source.Analysis.MasterAssetId, [], [], [new Scene(first.Mapping.Master)], AnalysisFeatureSet.Empty),
                new AnalysisSource(secondOriginalId, secondMasterId, [], [], [new Scene(second.Mapping.Master)], AnalysisFeatureSet.Empty)
            ],
            [first, second]);
        Dictionary<ArtifactId, MediaAsset> assets = source.Assets.ToDictionary();
        MediaMetadata secondMetadata = new(
            "mp4",
            3_000_000,
            [new VideoStreamMetadata(0, "h264", 1080, 1920, new FrameRate(30, 1), false, 0)],
            [new AudioStreamMetadata(1, "aac", 48_000, 2)]);
        assets[secondOriginalId] = new MediaAsset(secondOriginalId, secondMetadata);
        assets[secondMasterId] = new MediaAsset(secondMasterId, secondMetadata);
        EditPlan providerPlan = source.Plan with
        {
            Video = new VideoTrack([
                source.Plan.Video.Clips[0],
                source.Plan.Video.Clips[1] with { Mapping = second.Mapping }
            ])
        };
        TestProvider provider = new(providerPlan);
        InMemoryRevisionStore store = new();
        EditPlanPlanner planner = new(provider, new TestCostPolicy(1m), store, new InMemoryAttemptStore());
        PlanningRequest request = new(
            source.Plan.JobId,
            source.Plan.VariantId,
            compatibilityAnalysis,
            "Собери два источника",
            new ProductionSettings(6, true, false),
            assets,
            source.Templates,
            MultiSourceAnalysis: multiSourceAnalysis);

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await planner.PlanAsync(request, CancellationToken.None));

        Assert.Equal(3, created.Revision.Plan.SchemaVersion);
        Assert.Equal([source.Analysis.MasterAssetId, secondMasterId], created.Revision.Plan.Sources.Select(item => item.MasterAssetId));
        Assert.Equal([source.Analysis.MasterAssetId, secondMasterId], created.Revision.Plan.Video.Clips.Select(item => item.Mapping.MasterAssetId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderNetworkFailureEscapesForStageRetryWithoutRepair(bool duringEstimate)
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.NetworkFailure = duringEstimate ? "estimate" : "create";

        HttpRequestException exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("original integration diagnostic", exception.Message);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(duringEstimate ? 0 : 1, fixture.Provider.CreatePlanCount);
        Assert.Equal(duringEstimate ? 0 : 1, fixture.Attempts.Attempts.Count);
        if (!duringEstimate) Assert.Null(fixture.Attempts.Attempts[0].ActualCostUsd);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TransientProviderHttpFailureEscapesForStageRetry(HttpStatusCode statusCode)
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.NetworkStatusCode = statusCode;

        HttpRequestException exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal(statusCode, exception.StatusCode);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        Assert.Single(fixture.Attempts.Attempts);
        Assert.Null(fixture.Attempts.Attempts[0].ActualCostUsd);
    }

    [Fact]
    public async Task ProviderTimeoutEscapesForStageRetry()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.Timeout = true;

        TimeoutException exception = await Assert.ThrowsAsync<TimeoutException>(
            () => fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Contains("timed out", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        Assert.Single(fixture.Attempts.Attempts);
        Assert.Null(fixture.Attempts.Attempts[0].ActualCostUsd);
    }

    [Fact]
    public async Task PermanentProviderFailureIsRejectedWithoutRepair()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.PermanentFailure = true;

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.provider_failure", rejected.ErrorCode);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        PlanningAttemptRecord attempt = Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal("failed", attempt.Status);
        Assert.Equal("planning.provider_failure", attempt.ErrorCode);
    }

    [Fact]
    public async Task CancellationAfterProviderRequestRecordsUnknownCost()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.Cancel = true;
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Planner.PlanAsync(fixture.Request, cancellation.Token));

        Assert.Single(fixture.Attempts.Attempts);
        Assert.Null(fixture.Attempts.Attempts[0].ActualCostUsd);
    }

    [Fact]
    public async Task CancellationAfterPaidResponseRecordsActualCost()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        using CancellationTokenSource cancellation = new();
        fixture.Provider.CancellationToTrigger = cancellation;
        fixture.Store.CancelOnFind = true;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Planner.PlanAsync(fixture.Request, cancellation.Token));

        PlanningAttemptRecord attempt = Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal(fixture.Provider.ActualCostUsd, attempt.ActualCostUsd);
    }

    [Fact]
    public async Task SameInputCreatesOneValidDeterministicPlanFromKnownSegments()
    {
        PlanningFixture fixture = PlanningFixture.Create();

        PlanningResult first = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);
        PlanningResult second = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(first);
        PlanningResult.Existing existing = Assert.IsType<PlanningResult.Existing>(second);
        Assert.Equal(created.Revision.Plan, existing.Revision.Plan);
        Assert.Equal(created.Revision.PlanHash, existing.Revision.PlanHash);
        Assert.Empty(created.Revision.Plan.Audio.MusicClips);
        Assert.All(
            created.Revision.Plan.Video.Clips,
            clip => Assert.Contains(
                fixture.Analysis.AllowedSegments,
                segment => segment.Id == clip.SegmentId));
        Assert.Equal(1, fixture.Store.SaveCount);
        Assert.Equal(1, fixture.Provider.EstimateCostCount);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task AttemptIntentExistsBeforeProviderCallAndIsUpdatedOnSuccess()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        Guid? intentId = null;
        fixture.Provider.OnCreate = () =>
        {
            PlanningAttemptRecord intent = Assert.Single(fixture.Attempts.Attempts);
            Assert.Equal("started", intent.Status);
            Assert.Null(intent.ActualCostUsd);
            intentId = intent.AttemptId;
        };

        Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        PlanningAttemptRecord completed = Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal(intentId, completed.AttemptId);
        Assert.Equal("succeeded", completed.Status);
        Assert.Equal(fixture.Provider.ActualCostUsd, completed.ActualCostUsd);
    }

    [Fact]
    public async Task CreatedRevisionPreservesAuditForAllConfiguredEditingSkills()
    {
        PlanningFixture fixture = PlanningFixture.Create();

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        EditPlanAudit audit = Assert.IsType<EditPlanAudit>(created.Revision.Audit);
        Assert.Equal(1, audit.SchemaVersion);
        Assert.Equal(
            [
                "multi-clip-director",
                "semantic-story",
                "hook-builder",
                "smart-cut",
                "best-shot",
                "pacing-director",
                "speech-tightening",
                "caption-director",
                "visual-director",
                "smart-reframe",
                "audio-director"
            ],
            audit.Skills.Select(skill => skill.SkillId));
        Assert.All(audit.Skills, skill =>
        {
            Assert.Equal("1.0.0", skill.SkillVersion);
            Assert.True(Enum.IsDefined(skill.Status));
            Assert.False(skill.Reasons.IsDefault);
        });
    }

    [Fact]
    public void SkillDecisionChangeChangesRevisionHash()
    {
        EditPlan plan = ValidPlanFixture.Create().Plan;
        EditPlanAudit first = new(
            1,
            [new EditingSkillAuditEntry(
                "smart-cut",
                "1.0.0",
                EditingDecisionStatus.Applied,
                [new EditingDecisionReason("cut.applied", "First decision.")])]);
        EditPlanAudit second = first with
        {
            Skills = [first.Skills[0] with
            {
                Reasons = [new EditingDecisionReason("cut.applied", "Changed decision.")]
            }]
        };

        string firstHash = EditPlanRevisionIdentity.CalculateHash(plan, null, first);
        string repeatedHash = EditPlanRevisionIdentity.CalculateHash(plan, null, first);
        string secondHash = EditPlanRevisionIdentity.CalculateHash(plan, null, second);
        RevisionId firstRevisionId = EditPlanRevisionIdentity.CalculateRevisionId(plan, null, first);
        RevisionId secondRevisionId = EditPlanRevisionIdentity.CalculateRevisionId(plan, null, second);

        Assert.Equal(firstHash, repeatedHash);
        Assert.NotEqual(firstHash, secondHash);
        Assert.NotEqual(firstRevisionId, secondRevisionId);
    }

    [Fact]
    public async Task UnknownProviderSegmentIsRejectedAndNotSaved()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.ReturnUnknownSegment = true;

        PlanningResult result = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(result);
        Assert.Equal("planning.segment_unknown", rejected.ErrorCode);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(2, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task AlternativeVariantIdenticalToParentIsRejectedAndNotSaved()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        EditPlan parentPlan = fixture.Source.Plan with { VariantId = VariantId.New() };
        fixture.Store.ParentApproved = new EditPlanRevision(
            parentPlan.RevisionId,
            parentPlan.JobId,
            parentPlan.VariantId,
            "parent-hash",
            parentPlan,
            0m);

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.variant_not_diverse", rejected.ErrorCode);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(2, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ProviderCannotOmitMultiClipDirectorSelection()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        AnalysisResult approvedAnalysis = fixture.Analysis with
        {
            AllowedSegments = [.. fixture.Analysis.AllowedSegments.Select(segment => segment with { IsApproved = true })]
        };
        fixture.Request = fixture.Request with
        {
            Analysis = approvedAnalysis,
            MultiSourceAnalysis = AnalysisContractAdapter.ToMultiSource(approvedAnalysis)
        };
        fixture.Provider.OmitLastSegment = true;

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.required_segment_missing", rejected.ErrorCode);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(2, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ExceedingCostLimitWaitsForApprovalWithoutPaidCall()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.EstimatedCostUsd = 0.08m;
        fixture.CostPolicy.Limit = 0.05m;

        PlanningResult result = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        PlanningResult.WaitingForApproval waiting =
            Assert.IsType<PlanningResult.WaitingForApproval>(result);
        Assert.Equal(0.08m, waiting.EstimatedCostUsd);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ProviderResponseIsRetriedAtMostOnce()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.ReturnUnknownSegment = true;

        PlanningResult result = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        Assert.IsType<PlanningResult.Rejected>(result);
        Assert.Equal(2, fixture.Provider.CreatePlanCount);
        Assert.Equal(1, fixture.Provider.LastRepairAttempt);
    }

    [Fact]
    public async Task InvalidFirstResponseAndRepairAreRecordedInTotalCost()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.InvalidFirstResponse = true;

        PlanningResult result = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(result);
        Assert.Equal(0.02m, created.Revision.ActualCostUsd);
        Assert.Equal(2, fixture.Attempts.Attempts.Count);
        Assert.Equal(0.02m, fixture.Attempts.Attempts.Sum(attempt => attempt.ActualCostUsd ?? 0m));
        Assert.Equal("invalid", fixture.Attempts.Attempts[0].Status);
        Assert.Equal("succeeded", fixture.Attempts.Attempts[1].Status);
    }

    [Fact]
    public async Task InvalidStructuredProviderResponseUsesRepairAttempt()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.InvalidStructuredFirstResponse = true;

        PlanningResult result = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(result);
        Assert.Equal(0.02m, created.Revision.ActualCostUsd);
        Assert.Equal(2, fixture.Provider.CreatePlanCount);
        Assert.Equal(["invalid", "succeeded"], fixture.Attempts.Attempts.Select(attempt => attempt.Status));
    }

    [Fact]
    public async Task RepeatedInvalidStructuredProviderResponseIsRejectedAndNotSaved()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.InvalidStructuredResponse = true;

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.provider_response_invalid", rejected.ErrorCode);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(2, fixture.Provider.CreatePlanCount);
        Assert.Equal(["invalid", "invalid"], fixture.Attempts.Attempts.Select(attempt => attempt.Status));
        Assert.All(fixture.Attempts.Attempts, attempt => Assert.Equal(0.01m, attempt.ActualCostUsd));
    }

    [Fact]
    public async Task InvalidProviderResponseWithUnknownCostDoesNotTriggerRepair()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.InvalidStructuredResponseWithUnknownCost = true;

        PlanningResult.Rejected first = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        PlanningResult.Rejected resumed = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.provider_response_invalid", first.ErrorCode);
        Assert.Equal("planning.cost_unknown", resumed.ErrorCode);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        PlanningAttemptRecord attempt = Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal("failed", attempt.Status);
        Assert.Null(attempt.ActualCostUsd);
    }

    [Fact]
    public async Task UnexpectedProviderFailureCompletesAttemptAsUnknownAndBlocksRestart()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.UnexpectedFailure = true;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        PlanningResult.Rejected resumed = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("simulated adapter mapping failure", exception.Message);
        Assert.Equal("planning.cost_unknown", resumed.ErrorCode);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        PlanningAttemptRecord attempt = Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal("failed", attempt.Status);
        Assert.Null(attempt.ActualCostUsd);
        Assert.Equal(nameof(InvalidOperationException), attempt.ErrorCode);
        Assert.NotNull(attempt.CompletedAt);
    }

    [Fact]
    public async Task UnexpectedFailureAfterPaidResponseCompletesAttemptWithKnownCost()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Store.FailOnFind = true;

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("simulated post-response mapping failure", exception.Message);
        PlanningAttemptRecord attempt = Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal("failed", attempt.Status);
        Assert.Equal(fixture.Provider.ActualCostUsd, attempt.ActualCostUsd);
        Assert.Equal(nameof(InvalidOperationException), attempt.ErrorCode);
        Assert.NotNull(attempt.CompletedAt);
    }

    [Fact]
    public async Task ReorderedProviderClipsGetContiguousOutputTimeline()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.ReverseClips = true;

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal(
            created.Revision.Plan.Video.Clips.SkipLast(1).Select(clip => clip.Output.EndFrame),
            created.Revision.Plan.Video.Clips.Skip(1).Select(clip => clip.Output.StartFrame));
        Assert.Equal(0, created.Revision.Plan.Video.Clips[0].Output.StartFrame);
    }

    [Fact]
    public async Task RepairAttemptIsBlockedWhenAccumulatedCostExceedsBudget()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.InvalidFirstResponse = true;
        fixture.Provider.ActualCostUsd = 0.4m;
        fixture.Provider.EstimatedCostUsd = 0.4m;
        fixture.CostPolicy.Limit = 0.7m;

        PlanningResult result = await fixture.Planner.PlanAsync(
            fixture.Request,
            CancellationToken.None);

        PlanningResult.WaitingForApproval waiting = Assert.IsType<PlanningResult.WaitingForApproval>(result);
        Assert.Equal(0.4m, waiting.EstimatedCostUsd);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
        Assert.Single(fixture.Attempts.Attempts);
        Assert.Equal(0.4m, fixture.Attempts.Attempts[0].ActualCostUsd);
    }

    [Fact]
    public async Task ApprovedRepairResumesWithoutRepeatingInvalidAttempt()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.InvalidFirstResponse = true;
        fixture.Provider.ActualCostUsd = 0.4m;
        fixture.Provider.EstimatedCostUsd = 0.4m;
        fixture.CostPolicy.Limit = 0.7m;
        fixture.Request = fixture.Request with { TelegramUserId = 123, JobLimitUsd = 0.7m };

        PlanningResult.WaitingForApproval waiting = Assert.IsType<PlanningResult.WaitingForApproval>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.NotNull(waiting.Version);
        fixture.Approvals.ApproveLatest();

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal(0.8m, created.Revision.ActualCostUsd);
        Assert.Equal([0, 1], fixture.Provider.RepairAttempts);
    }

    [Fact]
    public async Task ApprovalDoesNotAuthorizeCallAfterJobLimitIsLowered()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Provider.EstimatedCostUsd = 0.11m;
        fixture.CostPolicy.Limit = 0.10m;
        fixture.Request = fixture.Request with { TelegramUserId = 123, JobLimitUsd = 0.10m };

        Assert.IsType<PlanningResult.WaitingForApproval>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        fixture.Approvals.ApproveLatest();
        fixture.CostPolicy.Limit = 0.05m;
        fixture.Request = fixture.Request with { JobLimitUsd = 0.05m };

        PlanningResult.WaitingForApproval waiting = Assert.IsType<PlanningResult.WaitingForApproval>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal(2, waiting.Version);
        Assert.Equal(0.05m, fixture.Approvals.Latest!.LimitUsd);
        Assert.Equal(PlanningApprovalStatus.Pending, fixture.Approvals.Latest.Status);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ProviderTargetDurationUsesEffectiveSmartCutMappings()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with
        {
            Settings = new ProductionSettings(null, true, false)
        };
        fixture.Planner = new EditPlanPlanner(
            fixture.Provider,
            fixture.CostPolicy,
            fixture.Store,
            fixture.Attempts,
            editingSkillEngine: new EditingSkillEngine([new FixedSmartCutSkill(fixture.Analysis)]));

        await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None);

        Assert.Equal(2, fixture.Provider.LastTargetDurationSeconds);
        Assert.All(fixture.Provider.LastAllowedSegments, segment => Assert.Equal(1_000_000, segment.DurationMicroseconds));
    }

    [Fact]
    public async Task StyleProfileSnapshotIsPassedToEditingContext()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        StyleProfile profile = CreateStyleProfile();
        FixedSmartCutSkill skill = new(fixture.Analysis);
        fixture.Request = fixture.Request with { StyleProfile = profile };
        fixture.Planner = new EditPlanPlanner(
            fixture.Provider,
            fixture.CostPolicy,
            fixture.Store,
            fixture.Attempts,
            editingSkillEngine: new EditingSkillEngine([skill]));

        await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None);

        Assert.Equal(profile.RevisionId, skill.LastContext?.StyleProfile?.RevisionId);
        Assert.Equal(profile.Fingerprint, skill.LastContext?.StyleProfile?.Fingerprint);
    }

    [Fact]
    public async Task StyleProfileSnapshotIsProjectedIntoCreatedRevision()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        StyleProfile profile = CreateStyleProfile(
            PaletteStyle.Warm,
            CaptionLayout.Center,
            TransitionKind.Dissolve,
            MotionLevel.High,
            confidenceFraction: 0.9m);
        fixture.Request = fixture.Request with { StyleProfile = profile };

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        PinnedStyleProfileProjection projection = Assert.IsType<PinnedStyleProfileProjection>(
            created.Revision.Presentation?.StyleProfile);
        Assert.Equal(profile.Id, projection.Id);
        Assert.Equal(profile.RevisionId, projection.RevisionId);
        Assert.Equal(profile.Fingerprint, projection.Fingerprint);
        Assert.Equal(profile.Provenance, projection.Provenance);
        Assert.Equal(PaletteStyle.Warm, projection.Palette);
        Assert.Equal(CaptionLayout.Center, projection.CaptionLayout);
        Assert.Equal(CaptionPreset.Emphasis, projection.CaptionPreset);
        Assert.Equal(TransitionKind.Dissolve, projection.TransitionKind);
        Assert.Equal(created.Revision.Presentation!.Style.FadeFrames, projection.TransitionDurationFrames);
        Assert.Equal(0.2m, projection.ZoomAmount);
    }

    [Fact]
    public async Task V3StyleProfileCreatesExactV6ExecutionSnapshot()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        StyleProfile profile = StyleProfileFixture.CreateV3();
        fixture.Request = fixture.Request with { StyleProfile = profile };

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        StyleExecutionProjection execution = Assert.IsType<StyleExecutionProjection>(
            created.Revision.Presentation?.StyleExecution);
        Assert.Equal(1, execution.ProjectionVersion);
        Assert.Equal(profile.Fingerprint, execution.RecipeIdentity);
        Assert.Equal<int>([45], execution.HardCutFrames);
        Assert.Equal([(0, 45), (45, 180)],
            execution.Shots.Select(shot => (shot.Output.StartFrame, shot.Output.EndFrame)));
        Assert.Equal<StyleMotionPreset>([StyleMotionPreset.SubtlePan, StyleMotionPreset.SubtleZoom],
            execution.Shots.Select(shot => shot.MotionPreset));
        Assert.Contains(execution.FallbackReasons,
            reason => reason.Code == "style.caption_measurement_unavailable");
    }

    [Fact]
    public async Task V3ProjectionRejectsRhythmThatCannotFitOutputFrames()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        ImmutableArray<ReferenceStyleShot> shots =
        [.. Enumerable.Range(0, 181).Select(index => new ReferenceStyleShot(
            index / 181m,
            (index + 1) / 181m,
            ReferenceMotionCategory.Static))];
        fixture.Request = fixture.Request with { StyleProfile = StyleProfileFixture.CreateV3(shots) };

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.style_source_insufficient", rejected.ErrorCode);
        Assert.Equal(0, fixture.Store.SaveCount);
        Assert.Equal(1, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task V4CaptionAppearanceIsPinnedIntoApprovedPresentation()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        CaptionAppearance appearance = new(StyleProfileFixture.CreateRecipe([0m, 1m]).Captions,
            CaptionFontPreset.RobotoCondensed, CaptionHighlightKind.ActiveWord, "#FFFF00", 0.001m, 0.9m, true);
        fixture.Request = fixture.Request with { StyleProfile = new StyleProfile(
            StyleProfileFixture.CreateV3(), StyleProfileRevisionId.New(), appearance) };

        var result = Assert.IsType<PlanningResult.Created>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal(appearance, result.Revision.Presentation!.CaptionAppearance);
        Assert.NotNull(result.Revision.Presentation!.StyleExecution);
    }

    [Fact]
    public async Task OwnerApprovedAppearanceIsUsedWithoutIncreasingModelConfidence()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        CaptionAppearance proposal = new(StyleProfileFixture.CreateRecipe([0m, 1m]).Captions,
            CaptionFontPreset.PTSerif, CaptionHighlightKind.None, "#111111", 0m, 0m, true, italic: true);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.SerializeToNode(proposal, options)!;
        json["ownerApproval"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"previewSha256":"ae73f938e7f5482d9cbe32265ebfb1fa7e29520915c30dc55eaa93e5e9decfba","approvedAt":"2026-12-24T12:00:00Z"}
            """);
        proposal = System.Text.Json.JsonSerializer.Deserialize<CaptionAppearance>(json.ToJsonString(), options)!;
        fixture.Request = fixture.Request with { StyleProfile = new StyleProfile(
            StyleProfileFixture.CreateV3(), StyleProfileRevisionId.New(), proposal) };

        var result = Assert.IsType<PlanningResult.Created>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.NotNull(result.Revision.Presentation!.CaptionAppearance);
        Assert.Equal(0m, result.Revision.Presentation.CaptionAppearance.ConfidenceFraction);
    }

    [Theory]
    [InlineData(4_000, 15)]
    [InlineData(1_000, 60)]
    public void V3PacingKeepsSourceDurationsInsteadOfLegacyMedian(int medianMilliseconds, int cutsPerMinute)
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with
        {
            Settings = new ProductionSettings(null, true, false),
            StyleProfile = StyleProfileFixture.CreateV3(pacing: new PacingStyleProfile(
                StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Known(cutsPerMinute, 1m),
                StyleMetric.Known(medianMilliseconds, 1m), StyleMetric.Unknown(), StyleMetric.Unknown(),
                StyleMetric.Known(medianMilliseconds, 1m)))
        };

        var result = Assert.IsType<PacingDecision>(new PacingDirectorSkill().Evaluate(new EditingContext(
            fixture.Analysis, fixture.Request.Settings, fixture.Request.Comment,
            StyleProfile: fixture.Request.StyleProfile)));

        Assert.Equal(EditingDecisionStatus.Applied, result.Status);
        Assert.Equal([90, 90], result.Shots.Select(shot => shot.Output.DurationFrames));
        Assert.Equal(180, result.Shots[^1].Output.EndFrame);
    }

    [Fact]
    public async Task V3ProjectionUsesOneKeyframeForOneFrameMotionShot()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with
        {
            StyleProfile = StyleProfileFixture.CreateV3(
            [
                new ReferenceStyleShot(0m, 1m / 180m, ReferenceMotionCategory.ZoomPan),
                new ReferenceStyleShot(1m / 180m, 1m, ReferenceMotionCategory.Static)
            ])
        };

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        StyleExecutionShot first = Assert.IsType<StyleExecutionProjection>(
            created.Revision.Presentation?.StyleExecution).Shots[0];
        Assert.Equal(new OutputRange(0, 1), first.Output);
        Assert.Single(first.MotionKeyframes);
        Assert.Equal(0, first.MotionKeyframes[0].OutputFrame);
    }

    [Fact]
    public void V3ProjectionAuditChangesRevisionIdentity()
    {
        EditPlan plan = ValidPlanFixture.Create().Plan;
        ReelsStyleConfiguration style = new ReelsProfileCatalog().Resolve(
            ReelsStyle.Auto,
            ValidPlanFixture.Create().Analysis);
        StyleExecutionProjection firstExecution = new(
            1,
            new string('a', 64),
            [],
            [new StyleExecutionShot(
                new OutputRange(0, plan.Output.DurationFrames),
                StyleMotionPreset.Static,
                [new StyleMotionKeyframe(0, 1m, 0m, 0m, StyleMotionEasing.Linear)])],
            [],
            [new EditingDecisionReason("style.caption_measurement_unavailable", "First reason.")]);
        ReelsPresentationPlan first = new(style, null, null, null, null, null, firstExecution);
        ReelsPresentationPlan second = first with
        {
            StyleExecution = firstExecution with
            {
                FallbackReasons = [new EditingDecisionReason("style.caption_measurement_unavailable", "Changed reason.")]
            }
        };

        Assert.NotEqual(
            EditPlanRevisionIdentity.CalculateHash(plan, first, null),
            EditPlanRevisionIdentity.CalculateHash(plan, second, null));
        Assert.NotEqual(
            EditPlanRevisionIdentity.CalculateRevisionId(plan, first, null),
            EditPlanRevisionIdentity.CalculateRevisionId(plan, second, null));
    }

    [Fact]
    public async Task UntrustedStyleProfileCategoriesUseSafeCurrentFallbacks()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        StyleProfile profile = CreateStyleProfile(
            PaletteStyle.Vibrant,
            CaptionLayout.FullFrame,
            TransitionKind.Wipe,
            MotionLevel.High,
            confidenceFraction: 0.49m);
        fixture.Request = fixture.Request with { StyleProfile = profile };

        PlanningResult.Created created = Assert.IsType<PlanningResult.Created>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        PinnedStyleProfileProjection projection = Assert.IsType<PinnedStyleProfileProjection>(
            created.Revision.Presentation?.StyleProfile);
        Assert.Equal(PaletteStyle.Neutral, projection.Palette);
        Assert.Equal(CaptionLayout.LowerThird, projection.CaptionLayout);
        Assert.Equal(CaptionPreset.Emphasis, projection.CaptionPreset);
        Assert.Equal(TransitionKind.Cut, projection.TransitionKind);
        Assert.Equal(0, projection.TransitionDurationFrames);
        Assert.Equal(created.Revision.Presentation!.Style.ZoomStrength, projection.ZoomAmount);
    }

    [Fact]
    public void DisabledCaptionsOverrideUnknownProfileLayoutWithNonePreset()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        StyleProfile profile = CreateStyleProfile();
        ReelsStyleConfiguration style = new ReelsProfileCatalog().Resolve(ReelsStyle.Auto, fixture.Analysis);

        PinnedStyleProfileProjection projection = PinnedStyleProfileProjection.Create(
            profile,
            captionsEnabled: false,
            style);

        Assert.Equal(CaptionLayout.None, projection.CaptionLayout);
        Assert.Equal(CaptionPreset.None, projection.CaptionPreset);
    }

    [Fact]
    public void StyleProfileProjectionChangesRevisionIdentity()
    {
        EditPlan plan = ValidPlanFixture.Create().Plan;
        StyleProfile firstProfile = CreateStyleProfile(
            PaletteStyle.Warm,
            CaptionLayout.LowerThird,
            TransitionKind.Cut,
            MotionLevel.Low,
            1m);
        StyleProfile secondProfile = CreateStyleProfile(
            PaletteStyle.Cool,
            CaptionLayout.LowerThird,
            TransitionKind.Cut,
            MotionLevel.Low,
            1m);
        ReelsStyleConfiguration style = new ReelsProfileCatalog().Resolve(ReelsStyle.Auto, ValidPlanFixture.Create().Analysis);
        ReelsPresentationPlan first = new(style, null, null, null, null,
            PinnedStyleProfileProjection.Create(firstProfile, captionsEnabled: true, style));
        ReelsPresentationPlan second = first with
        {
            StyleProfile = PinnedStyleProfileProjection.Create(secondProfile, captionsEnabled: true, style)
        };

        Assert.NotEqual(
            EditPlanRevisionIdentity.CalculateHash(plan, first, null),
            EditPlanRevisionIdentity.CalculateHash(plan, second, null));
        Assert.NotEqual(
            EditPlanRevisionIdentity.CalculateRevisionId(plan, first, null),
            EditPlanRevisionIdentity.CalculateRevisionId(plan, second, null));
    }

    [Fact]
    public async Task PreviousPaidAttemptCountsAgainstRetryBudget()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.CostPolicy.Limit = 0.10m;
        fixture.Provider.EstimatedCostUsd = 0.06m;
        fixture.Attempts.Attempts.Add(new PlanningAttemptRecord(
            Guid.NewGuid(), fixture.Request.JobId, fixture.Request.VariantId,
            1, 0, 0.06m, 0.06m, "failed", "provider.timeout", "timeout", DateTimeOffset.UtcNow));

        PlanningResult result = await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None);

        Assert.IsType<PlanningResult.WaitingForApproval>(result);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task UnknownActualCostBlocksAnotherProviderCall()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Attempts.Attempts.Add(new PlanningAttemptRecord(
            Guid.NewGuid(), fixture.Request.JobId, fixture.Request.VariantId,
            1, 0, 0.06m, null, "started", null, null, DateTimeOffset.UtcNow));

        PlanningResult.Rejected rejected = Assert.IsType<PlanningResult.Rejected>(
            await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));

        Assert.Equal("planning.cost_unknown", rejected.ErrorCode);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ChronologicalAnalysisOverridesProviderSceneReordering()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with
        {
            Settings = new ProductionSettings(null, true, false),
            Analysis = fixture.Analysis with { SchemaVersion = 4,
                AllowedSegments = fixture.Analysis.AllowedSegments.Select(segment => segment with { IsApproved = true }).ToImmutableArray() }
        };
        fixture.Provider.ReverseClips = true;
        var result = Assert.IsType<PlanningResult.Created>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.Equal(new OriginalRange[] { new(1_000_000, 4_000_000), new(5_000_000, 8_000_000) },
            result.Revision.Plan.Video.Clips.Select(clip => clip.Mapping.Original).ToArray());
        Assert.Equal(new OutputRange[] { new(0, 90), new(90, 180) }, result.Revision.Plan.Video.Clips.Select(clip => clip.Output).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChronologicalAnalysisKeepsEveryRetainedSegmentExactlyOnce(bool omit)
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with
        {
            Settings = new ProductionSettings(null, true, false),
            Analysis = fixture.Analysis with { SchemaVersion = 4,
                Features = new AnalysisFeatureSet(fixture.Analysis.AllowedSegments.Select(segment =>
                    new SegmentAnalysisFeatures(segment.Id, 0m, 0.5m, 0.5m, 0m, 0m, 1m, "same-shot")).ToImmutableArray()),
                AllowedSegments = fixture.Analysis.AllowedSegments.Select(segment => segment with { IsApproved = true }).ToImmutableArray() }
        };
        fixture.Provider.OmitLastSegment = omit;
        fixture.Provider.RepeatFirstClip = !omit;
        var result = Assert.IsType<PlanningResult.Created>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.Equal(2, result.Revision.Plan.Video.Clips.Length);
        Assert.Equal(180, result.Revision.Plan.Output.DurationFrames);
        Assert.Equal(new long[] { 1_000_000, 5_000_000 }, result.Revision.Plan.Video.Clips.Select(clip => clip.Mapping.Original.StartMicroseconds).ToArray());
    }

    [Fact]
    public async Task ChronologicalAnalysisPreservesSpeechTimingAndUsesSourceCutsInsteadOfReferenceRhythm()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with
        {
            Settings = new ProductionSettings(null, true, false),
            StyleProfile = StyleProfileFixture.CreateV3(),
            Analysis = fixture.Analysis with
            {
                SchemaVersion = 4,
                Speech = [new("first", new(0, 3_000_000), [new("first", new(1_000_000, 2_000_000))]),
                    new("second", new(3_000_000, 6_000_000), [new("second", new(4_000_000, 5_000_000))])],
                Pauses = [new(0, 1_000_000), new(2_000_000, 4_000_000), new(5_000_000, 6_000_000)],
                AllowedSegments = fixture.Analysis.AllowedSegments.Select(segment => segment with { IsApproved = true }).ToImmutableArray()
            }
        };
        var result = Assert.IsType<PlanningResult.Created>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.Equal(180, result.Revision.Plan.Output.DurationFrames);
        Assert.Equal(new int[] { 90 }, result.Revision.Presentation!.StyleExecution!.HardCutFrames.ToArray());
        Assert.Equal(new OutputRange[] { new(30, 60), new(120, 150) },
            result.Revision.Presentation.Captions!.Groups.SelectMany(group => group.Words).Select(word => word.Output).ToArray());
        Assert.Equal(new string[] { "first", "second" }, result.Revision.Plan.Captions.Items.Select(item => item.Text).ToArray());
    }

    [Fact]
    public async Task ChronologicalAnalysisRejectsConflictingExactDurationBeforePaidPlanning()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        fixture.Request = fixture.Request with { Settings = new ProductionSettings(2, true, false),
            Analysis = fixture.Analysis with { SchemaVersion = 4,
                AllowedSegments = fixture.Analysis.AllowedSegments.Select(segment => segment with { IsApproved = true }).ToImmutableArray() } };
        var result = Assert.IsType<PlanningResult.Rejected>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.Equal("planning.source_duration_conflict", result.ErrorCode);
        Assert.Equal(0, fixture.Provider.CreatePlanCount);
    }

    [Fact]
    public async Task ChronologicalTimelineDoesNotAccumulatePerSegmentFrameRounding()
    {
        PlanningFixture fixture = PlanningFixture.Create();
        var first = fixture.Analysis.AllowedSegments[0];
        var second = fixture.Analysis.AllowedSegments[1];
        fixture.Request = fixture.Request with { Settings = new ProductionSettings(null, false, false),
            StyleProfile = StyleProfileFixture.CreateV3(),
            Analysis = fixture.Analysis with { SchemaVersion = 4, AllowedSegments = [
                first with { IsApproved = true, Mapping = first.Mapping with { Master = new(0, 1_020_000), Original = new(1_000_000, 2_020_000) } },
                second with { IsApproved = true, Mapping = second.Mapping with { Master = new(1_020_000, 2_040_000), Original = new(3_000_000, 4_020_000) } }] } };
        var result = Assert.IsType<PlanningResult.Created>(await fixture.Planner.PlanAsync(fixture.Request, CancellationToken.None));
        Assert.Equal(61, result.Revision.Plan.Output.DurationFrames);
        Assert.Equal(new OutputRange[] { new(0, 30), new(30, 61) }, result.Revision.Plan.Video.Clips.Select(clip => clip.Output).ToArray());
    }

    private sealed class PlanningFixture
    {
        public required ValidPlanFixture Source { get; init; }
        public required TestProvider Provider { get; init; }
        public required InMemoryRevisionStore Store { get; init; }
        public required InMemoryAttemptStore Attempts { get; init; }
        public required InMemoryApprovalStore Approvals { get; init; }
        public required PlanningRequest Request { get; set; }
        public EditPlanPlanner Planner { get; set; } = null!;
        public required TestCostPolicy CostPolicy { get; init; }
        public AnalysisResult Analysis => Source.Analysis;

        public static PlanningFixture Create()
        {
            ValidPlanFixture source = ValidPlanFixture.Create();
            TestProvider provider = new(source.Plan);
            InMemoryRevisionStore store = new();
            InMemoryAttemptStore attempts = new();
            store.CompleteAttempt = attempt => attempts.SaveAsync(attempt, CancellationToken.None);
            InMemoryApprovalStore approvals = new();
            TestCostPolicy costPolicy = new(1m);
            PlanningFixture fixture = new()
            {
                Source = source,
                Provider = provider,
                Store = store,
                Attempts = attempts,
                Approvals = approvals,
                CostPolicy = costPolicy,
                Request = new PlanningRequest(
                    source.Plan.JobId,
                    source.Plan.VariantId,
                    source.Analysis,
                    "Сделай динамично и добавь субтитры",
                    new ProductionSettings(6, true, false),
                    source.Assets,
                    new Dictionary<TemplateId, TemplateDefinition>
                    {
                        [TemplateId.Dynamic] = source.Templates[TemplateId.Dynamic]
                    })
            };
            fixture.Planner = new EditPlanPlanner(provider, costPolicy, store, attempts, approvals);
            return fixture;
        }
    }

    private sealed class TestProvider : IEditPlanProvider
    {
        private readonly ProviderPlanResponse response;
        public decimal EstimatedCostUsd { get; set; } = 0.01m;
        public decimal ActualCostUsd { get; set; } = 0.01m;
        public bool ReturnUnknownSegment { get; set; }
        public bool OmitLastSegment { get; set; }
        public bool InvalidFirstResponse { get; set; }
        public bool InvalidStructuredFirstResponse { get; set; }
        public bool InvalidStructuredResponse { get; set; }
        public bool InvalidStructuredResponseWithUnknownCost { get; set; }
        public bool ReverseClips { get; set; }
        public bool RepeatFirstClip { get; set; }
        public string? NetworkFailure { get; set; }
        public HttpStatusCode? NetworkStatusCode { get; set; }
        public bool Timeout { get; set; }
        public bool PermanentFailure { get; set; }
        public bool UnexpectedFailure { get; set; }
        public bool Cancel { get; set; }
        public CancellationTokenSource? CancellationToTrigger { get; set; }
        public Action? OnCreate { get; set; }
        public int CreatePlanCount { get; private set; }
        public int EstimateCostCount { get; private set; }
        public int LastRepairAttempt { get; private set; }
        public int? LastTargetDurationSeconds { get; private set; }
        public ImmutableArray<ProviderSegment> LastAllowedSegments { get; private set; } = [];
        public List<int> RepairAttempts { get; } = [];

        public TestProvider(EditPlan plan)
        {
            response = new ProviderPlanResponse(
                1,
                plan.Seed,
                plan.Video.Clips.Select(clip => new ProviderVideoClip(
                    clip.SegmentId,
                    clip.Output,
                    clip.Crop)).ToImmutableArray(),
                plan.Captions.Items.Select(caption => new ProviderCaption(
                    caption.Text,
                    caption.Output)).ToImmutableArray(),
                ActualCostUsd);
        }

        public Task<PlanningCostEstimate> EstimateCostAsync(
            ProviderPlanningRequest request,
            CancellationToken cancellationToken)
        {
            EstimateCostCount++;
            LastTargetDurationSeconds = request.TargetDurationSeconds;
            LastAllowedSegments = request.AllowedSegments;
            return NetworkFailure == "estimate"
                ? throw new HttpRequestException("original integration diagnostic")
                : Task.FromResult(new PlanningCostEstimate(
                    EstimatedCostUsd,
                    "fake",
                    "deterministic"));
        }

        public Task<ProviderPlanResult> CreatePlanAsync(
            ProviderPlanningRequest request,
            CancellationToken cancellationToken)
        {
            CreatePlanCount++;
            RepairAttempts.Add(request.RepairAttempt);
            OnCreate?.Invoke();
            if (UnexpectedFailure) throw new InvalidOperationException("simulated adapter mapping failure");
            if (Cancel) throw new OperationCanceledException(cancellationToken);
            if (Timeout)
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.TimedOut(
                    "planning.provider_timeout",
                    "The provider request timed out."));
            if (NetworkStatusCode is HttpStatusCode statusCode)
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.TransientFailure(
                    "planning.provider_transient",
                    "transient provider diagnostic",
                    statusCode));
            if (NetworkFailure == "create")
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.TransientFailure(
                    "planning.provider_transient",
                    "original integration diagnostic"));
            if (PermanentFailure)
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.PermanentFailure(
                    "planning.provider_failure",
                    "permanent provider diagnostic",
                    HttpStatusCode.BadRequest));
            CancellationToTrigger?.Cancel();
            LastRepairAttempt = request.RepairAttempt;
            if (InvalidStructuredResponseWithUnknownCost)
            {
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.InvalidResponse(
                    "planning.provider_response_invalid",
                    "DeepSeek returned an invalid structured planning response.",
                    null));
            }
            if (InvalidStructuredResponse || InvalidStructuredFirstResponse && request.RepairAttempt == 0)
            {
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.InvalidResponse(
                    "planning.provider_response_invalid",
                    "DeepSeek returned an invalid structured planning response.",
                    ActualCostUsd));
            }
            if (ReturnUnknownSegment || (InvalidFirstResponse && request.RepairAttempt == 0))
            {
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(response with
                {
                    VideoClips = response.VideoClips.SetItem(
                        0,
                        response.VideoClips[0] with { SegmentId = SegmentId.New() }),
                    ActualCostUsd = ActualCostUsd
                }));
            }

            if (OmitLastSegment)
            {
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(response with
                {
                    VideoClips = response.VideoClips.RemoveAt(response.VideoClips.Length - 1),
                    ActualCostUsd = ActualCostUsd
                }));
            }

            if (ReverseClips)
            {
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(response with
                {
                    VideoClips = response.VideoClips.Reverse().ToImmutableArray(),
                    ActualCostUsd = ActualCostUsd
                }));
            }

            if (RepeatFirstClip)
                return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(response with
                { VideoClips = response.VideoClips.Add(response.VideoClips[0]), ActualCostUsd = ActualCostUsd }));

            return Task.FromResult<ProviderPlanResult>(
                new ProviderPlanResult.Succeeded(response with { ActualCostUsd = ActualCostUsd }));
        }
    }

    private sealed class FixedSmartCutSkill(AnalysisResult analysis) : IEditingSkill
    {
        public string Id => "smart-cut";
        public string Version => "test";
        public ImmutableArray<string> Prerequisites => [];

        public EditingContext? LastContext { get; private set; }

        public EditingDecision Evaluate(EditingContext context)
        {
            LastContext = context;
            return new SmartCutDecision(
                Id,
                Version,
                EditingDecisionStatus.Applied,
                [],
                analysis.AllowedSegments.Select(segment => new SmartCutEdit(
                    segment.Id,
                    segment.Mapping with
                    {
                        Master = new MasterRange(
                            segment.Mapping.Master.StartMicroseconds,
                            segment.Mapping.Master.StartMicroseconds + 1_000_000)
                    },
                    "test-boundary")).ToImmutableArray());
        }
    }

    private static StyleProfile CreateStyleProfile(
        PaletteStyle palette = PaletteStyle.Unknown,
        CaptionLayout captions = CaptionLayout.Unknown,
        TransitionKind transition = TransitionKind.Unknown,
        MotionLevel motion = MotionLevel.Unknown,
        decimal confidenceFraction = 0m) => new(
        StyleProfileId.New(),
        StyleProfileRevisionId.New(),
        new PacingStyleProfile(
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown()),
        new SpeechStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
        new VisualStyleProfile(
            new StyleCategory<MotionLevel>(motion, confidenceFraction),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            new StyleCategory<PaletteStyle>(palette, confidenceFraction),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(new StyleCategory<CaptionLayout>(captions, confidenceFraction)),
        new TransitionStyleProfile(new StyleCategory<TransitionKind>(transition, confidenceFraction)),
        new AudioStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown()),
        [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]);

    private sealed class TestCostPolicy(decimal limit) : IPlanningCostPolicy
    {
        public decimal Limit { get; set; } = limit;

        public PlanningCostDecision Decide(PlanningCostEstimate estimate, decimal accumulatedActualCostUsd) =>
            accumulatedActualCostUsd + estimate.EstimatedCostUsd > Limit
                ? new PlanningCostDecision(false, true, "Approval is required.")
                : new PlanningCostDecision(true, false, null);
    }

    private sealed class InMemoryRevisionStore : IEditPlanRevisionStore
    {
        private EditPlanRevision? revision;
        public int SaveCount { get; private set; }
        public EditPlanRevision? ParentApproved { get; set; }
        public bool CancelOnFind { get; set; }
        public bool FailOnFind { get; set; }
        public Func<PlanningAttemptRecord, Task>? CompleteAttempt { get; set; }

        public Task<EditPlanRevision?> FindParentApprovedAsync(
            JobId jobId,
            VariantId variantId,
            CancellationToken cancellationToken) =>
            Task.FromResult(ParentApproved);

        public Task<EditPlanRevision?> GetAsync(
            RevisionId revisionId,
            CancellationToken cancellationToken) =>
            Task.FromResult(revision?.RevisionId == revisionId ? revision : null);

        public Task<EditPlanRevision?> FindApprovedAsync(
            JobId jobId,
            VariantId variantId,
            CancellationToken cancellationToken) =>
            Task.FromResult(revision is { JobId: var storedJob, VariantId: var storedVariant }
                && storedJob == jobId
                && storedVariant == variantId
                    ? revision
                    : null);

        public Task<EditPlanRevision?> FindAsync(
            JobId jobId,
            VariantId variantId,
            string planHash,
            CancellationToken cancellationToken)
        {
            if (CancelOnFind) throw new OperationCanceledException(cancellationToken);
            if (FailOnFind) throw new InvalidOperationException("simulated post-response mapping failure");
            return Task.FromResult(revision is { JobId: var storedJob, VariantId: var storedVariant, PlanHash: var storedHash }
                && storedJob == jobId
                && storedVariant == variantId
                && storedHash == planHash
                    ? revision
                    : null);
        }

        public Task<EditPlanRevision> SaveAsync(
            EditPlan plan,
            string planHash,
            decimal actualCostUsd,
            CancellationToken cancellationToken)
            => SaveAsync(plan, planHash, actualCostUsd, null, null, cancellationToken);

        public Task<EditPlanRevision> SaveAsync(
            EditPlan plan,
            string planHash,
            decimal actualCostUsd,
            ReelsPresentationPlan? presentation,
            EditPlanAudit? audit,
            CancellationToken cancellationToken)
        {
            SaveCount++;
            revision = new EditPlanRevision(
                plan.RevisionId,
                plan.JobId,
                plan.VariantId,
                planHash,
                plan,
                actualCostUsd,
                presentation,
                audit);
            return Task.FromResult(revision);
        }

        public async Task<EditPlanRevision> CompletePlanningAsync(
            EditPlan plan,
            string planHash,
            decimal actualCostUsd,
            ReelsPresentationPlan? presentation,
            EditPlanAudit? audit,
            PlanningAttemptRecord completedAttempt,
            CancellationToken cancellationToken)
        {
            EditPlanRevision saved = await SaveAsync(
                plan, planHash, actualCostUsd, presentation, audit, cancellationToken);
            if (CompleteAttempt is not null) await CompleteAttempt(completedAttempt);
            return saved;
        }
    }

    private sealed class InMemoryAttemptStore : IPlanningAttemptStore
    {
        public List<PlanningAttemptRecord> Attempts { get; } = [];

        public Task<PlanningCostLedger> GetLedgerAsync(
            JobId jobId,
            VariantId variantId,
            CancellationToken cancellationToken)
        {
            PlanningAttemptRecord[] attempts = [.. Attempts.Where(attempt => attempt.JobId == jobId)];
            if (attempts.Any(attempt => attempt.ActualCostUsd is null))
                return Task.FromResult(new PlanningCostLedger(
                    PlanningCostLedgerState.Unknown, null, attempts.Where(attempt => attempt.VariantId == variantId)
                        .Select(attempt => attempt.RepairAttempt + 1).DefaultIfEmpty().Max()));
            return Task.FromResult(new PlanningCostLedger(
                PlanningCostLedgerState.Known,
                attempts.Sum(attempt => attempt.ActualCostUsd),
                attempts.Where(attempt => attempt.VariantId == variantId)
                    .Select(attempt => attempt.RepairAttempt + 1).DefaultIfEmpty().Max()));
        }

        public Task SaveAsync(PlanningAttemptRecord attempt, CancellationToken cancellationToken)
        {
            int index = Attempts.FindIndex(existing => existing.AttemptId == attempt.AttemptId);
            if (index < 0) Attempts.Add(attempt);
            else Attempts[index] = attempt;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryApprovalStore : IPlanningApprovalStore
    {
        private PlanningApproval? approval;

        public PlanningApproval? Latest => approval;

        public Task<PlanningApproval?> FindAsync(
            JobId jobId,
            VariantId variantId,
            CancellationToken cancellationToken) => Task.FromResult(approval);

        public Task<PlanningApproval> SavePendingAsync(
            JobId jobId,
            VariantId variantId,
            long telegramUserId,
            int repairAttempt,
            decimal estimatedCostUsd,
            decimal accumulatedActualCostUsd,
            decimal limitUsd,
            CancellationToken cancellationToken)
        {
            if (approval is { Status: PlanningApprovalStatus.Pending }) return Task.FromResult(approval);
            approval = new PlanningApproval(
                Guid.NewGuid(), jobId, variantId, telegramUserId, (approval?.Version ?? 0) + 1, repairAttempt,
                estimatedCostUsd, accumulatedActualCostUsd, limitUsd,
                PlanningApprovalStatus.Pending, DateTimeOffset.UtcNow, null);
            return Task.FromResult(approval);
        }

        public Task<PlanningApprovalResult> ResolveAsync(
            JobId jobId,
            VariantId variantId,
            long telegramUserId,
            int version,
            PlanningApprovalDecision decision,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public void ApproveLatest() => approval = approval! with
        {
            Status = PlanningApprovalStatus.Approved,
            DecidedAt = DateTimeOffset.UtcNow
        };
    }
}
