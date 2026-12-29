using System.Collections.Immutable;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.UnitTests.Fixtures;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class CreateStyleProfileUseCaseTests
{
    private static readonly Guid SessionId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const long UserId = 123;

    [Fact]
    public async Task CaptionRevisionPreservesExistingNonCaptionMeasurements()
    {
        List<string> calls = [];
        StyleProfile basis = StyleProfileFixture.CreateV3();
        var useCase = CreateUseCase(calls, new RecordingStore(calls),
            new StyleProfileArtifactPublicationResult.Published(ArtifactId.New()), baseProfile: basis);

        var result = Assert.IsType<CreateStyleProfileResult.Created>(await useCase.ExecuteAsync(new(SessionId, UserId), CancellationToken.None));

        Assert.Equal(basis.Id, result.Revision.Profile.Id);
        Assert.Equal(basis.Pacing, result.Revision.Profile.Pacing);
        Assert.Equal(basis.Speech, result.Revision.Profile.Speech);
        Assert.Equal(basis.Audio, result.Revision.Profile.Audio);
        Assert.Equal(basis.Visual, result.Revision.Profile.Visual);
        Assert.Equal(basis.ReferenceAnalysis, result.Revision.Profile.ReferenceAnalysis);
        Assert.NotEqual(basis.RevisionId, result.Revision.Profile.RevisionId);
    }

    [Fact]
    public async Task PublishedV4ContainsValidatedCaptionAppearance()
    {
        List<string> calls = [];
        CaptionAppearance appearance = new(new CaptionRecipe(0.1m, 0.6m, 0.8m, 0.2m, 0.04m,
            CaptionWeight.Bold, "#FFFFFF", "#000000", 0m, CaptionBorder.Outline, CaptionCasing.Uppercase,
            CaptionAnimationKind.None, 1), CaptionFontPreset.Montserrat, CaptionHighlightKind.None, "#FFFF00", 0.001m, 0.9m, true);
        var useCase = CreateUseCase(calls, new RecordingStore(calls),
            new StyleProfileArtifactPublicationResult.Published(ArtifactId.New()), visionProvider: new SuccessfulVisionProvider(appearance));

        var result = Assert.IsType<CreateStyleProfileResult.Created>(await useCase.ExecuteAsync(new(SessionId, UserId), CancellationToken.None));

        Assert.Equal(4, result.Revision.Profile.SchemaVersion);
        Assert.Equal(appearance, result.Revision.Profile.CaptionAppearance);
    }

    [Fact]
    public async Task ValidAnalysisPublishesProfileArtifactBeforeStorePublication()
    {
        List<string> calls = [];
        RecordingStore store = new(calls);
        CreateStyleProfileUseCase useCase = CreateUseCase(
            calls,
            store,
            new StyleProfileArtifactPublicationResult.Published(ArtifactId.New()));

        CreateStyleProfileResult result = await useCase.ExecuteAsync(
            new CreateStyleProfileCommand(SessionId, UserId),
            CancellationToken.None);

        CreateStyleProfileResult.Created created = Assert.IsType<CreateStyleProfileResult.Created>(result);
        Assert.Equal(["mimic", "publisher", "store"], calls);
        Assert.Equal(4, created.Revision.Profile.SchemaVersion);
        Assert.NotNull(created.Revision.Profile.ReferenceAnalysis);
        Assert.Contains(created.Revision.Profile.Provenance, item =>
            item.AnalyzerId == "mimic-reels-mcp" && item.AnalyzerVersion == "0.4.0");
        Assert.Contains(created.Revision.Profile.Provenance, item =>
            item.AnalyzerId == "mimic-reels-mcp-commit" && item.AnalyzerVersion == new string('b', 40));
        Assert.Contains(created.Revision.Profile.Provenance, item =>
            item.AnalyzerId == "mimic-analyze-reference-schema" && item.AnalyzerVersion == new string('c', 64));
        Assert.Equal(PaletteStyle.Warm, created.Revision.Profile.Visual.Palette.Value);
        Assert.Equal(CaptionLayout.Unknown, created.Revision.Profile.Captions.Layout.Value);
        Assert.Equal(TransitionKind.Cut, created.Revision.Profile.Transitions.DominantKind.Value);
        Assert.Equal(VisualHookKind.ProductReveal, created.Revision.Profile.Visual.Hook.Value);
    }

    [Fact]
    public async Task FailedArtifactPublisherDoesNotPublishToStore()
    {
        List<string> calls = [];
        RecordingStore store = new(calls);
        CreateStyleProfileUseCase useCase = CreateUseCase(
            calls,
            store,
            new StyleProfileArtifactPublicationResult.Failed("style_profile.publish_failed", "publish failed"));

        CreateStyleProfileResult result = await useCase.ExecuteAsync(
            new CreateStyleProfileCommand(SessionId, UserId),
            CancellationToken.None);

        CreateStyleProfileResult.Failed failed = Assert.IsType<CreateStyleProfileResult.Failed>(result);
        Assert.Equal("style_profile.publish_failed", failed.ErrorCode);
        Assert.Equal(["mimic", "publisher"], calls);
        Assert.Equal(0, store.PublishCallCount);
    }

    [Fact]
    public async Task FailedStructureAnalysisDoesNotPublishOrCallPaidAnalysis()
    {
        List<string> calls = [];
        RecordingStore store = new(calls);
        RecordingVisionProvider visionProvider = new(calls);
        CreateStyleProfileUseCase useCase = CreateUseCase(
            calls,
            store,
            new StyleProfileArtifactPublicationResult.Published(ArtifactId.New()),
            new FailedStructureAnalyzer(calls),
            visionProvider);

        CreateStyleProfileResult result = await useCase.ExecuteAsync(
            new CreateStyleProfileCommand(SessionId, UserId),
            CancellationToken.None);

        CreateStyleProfileResult.Failed failed = Assert.IsType<CreateStyleProfileResult.Failed>(result);
        Assert.Equal("analysis.mimic_output_invalid", failed.ErrorCode);
        Assert.Equal(["mimic"], calls);
        Assert.Equal(0, visionProvider.AnalyzeCallCount);
        Assert.Equal(0, store.PublishCallCount);
    }

    [Fact]
    public async Task StructureReferenceHashMismatchDoesNotPublishOrCallPaidAnalysis()
    {
        List<string> calls = [];
        RecordingStore store = new(calls);
        RecordingVisionProvider visionProvider = new(calls);
        CreateStyleProfileUseCase useCase = CreateUseCase(
            calls,
            store,
            new StyleProfileArtifactPublicationResult.Published(ArtifactId.New()),
            new RecordingStructureAnalyzer(calls, new string('d', 64)),
            visionProvider);

        CreateStyleProfileResult result = await useCase.ExecuteAsync(
            new CreateStyleProfileCommand(SessionId, UserId),
            CancellationToken.None);

        Assert.Equal(
            "analysis.mimic_reference_hash_mismatch",
            Assert.IsType<CreateStyleProfileResult.Failed>(result).ErrorCode);
        Assert.Equal(["mimic"], calls);
        Assert.Equal(0, visionProvider.AnalyzeCallCount);
        Assert.Equal(0, store.PublishCallCount);
    }

    [Fact]
    public async Task UnknownStructureResultStopsWithoutCallingPaidAnalysis()
    {
        List<string> calls = [];
        RecordingStore store = new(calls);
        RecordingVisionProvider visionProvider = new(calls);
        CreateStyleProfileUseCase useCase = CreateUseCase(
            calls,
            store,
            new StyleProfileArtifactPublicationResult.Published(ArtifactId.New()),
            new UnknownStructureAnalyzer(calls),
            visionProvider);

        CreateStyleProfileResult result = await useCase.ExecuteAsync(
            new CreateStyleProfileCommand(SessionId, UserId),
            CancellationToken.None);

        CreateStyleProfileResult.UnknownResult unknown =
            Assert.IsType<CreateStyleProfileResult.UnknownResult>(result);
        Assert.Equal("analysis.mimic_unknown_result", unknown.ErrorCode);
        Assert.Equal(["mimic"], calls);
        Assert.Equal(0, visionProvider.AnalyzeCallCount);
        Assert.Equal(0, store.PublishCallCount);
    }

    private static CreateStyleProfileUseCase CreateUseCase(
        List<string> calls,
        RecordingStore store,
        StyleProfileArtifactPublicationResult publicationResult,
        IReferenceStyleStructureAnalyzer? structureAnalyzer = null,
        IStyleVisionProvider? visionProvider = null,
        StyleProfile? baseProfile = null)
    {
        StyleVisionAnalyzer visionAnalyzer = new(
            visionProvider ?? new SuccessfulVisionProvider(),
            new EmptyAttemptStore(),
            new EmptyApprovalStore());
        return new CreateStyleProfileUseCase(
            new LoadedReferenceSource(baseProfile),
            new SuccessfulReferenceAnalyzer(),
            visionAnalyzer,
            structureAnalyzer ?? new RecordingStructureAnalyzer(calls),
            new RecordingPublisher(calls, publicationResult),
            store);
    }

    private static StyleReferenceAnalysis CreateLocalAnalysis() => new(
        new PacingStyleProfile(
            StyleMetric.Known(30_000m, 1m),
            StyleMetric.Known(12m, 1m),
            StyleMetric.Known(22m, 1m),
            StyleMetric.Known(1_200m, 1m),
            StyleMetric.Known(800m, 1m),
            StyleMetric.Known(1_700m, 1m),
            StyleMetric.Known(900m, 1m)),
        new SpeechStyleProfile(
            StyleMetric.Known(0.7m, 1m),
            StyleMetric.Known(300m, 1m),
            StyleMetric.Known(140m, 1m)),
        new VisualStyleProfile(
            new StyleCategory<MotionLevel>(MotionLevel.High, 1m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Balanced, 1m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Warm, 1m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.LowerThird, 1m)),
        new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Cut, 1m)),
        new AudioStyleProfile(StyleMetric.Known(-16m, 1m), StyleMetric.Known(-1m, 1m)),
        [new StyleProfileProvenance("local", "1.0", new string('a', 64))],
        []);

    private sealed class LoadedReferenceSource(StyleProfile? baseProfile = null) : IStyleProfileReferenceSource
    {
        public Task<StyleProfileReferenceSourceResult> LoadAsync(
            Guid sessionId,
            long telegramUserId,
            CancellationToken cancellationToken) =>
            Task.FromResult<StyleProfileReferenceSourceResult>(new StyleProfileReferenceSourceResult.Loaded(
                new StyleProfileReference(
                    ArtifactId.New(),
                    new StyleReferenceAnalysisRequest("reference.mp4", new string('a', 64)),
                    1m,
                    0.5m) { BaseProfile = baseProfile }));

        public Task<StyleProfileFrameSourceResult> LoadFramesAsync(
            Guid sessionId,
            IReadOnlyList<StyleReferenceFrame> frames,
            CancellationToken cancellationToken) =>
            Task.FromResult<StyleProfileFrameSourceResult>(
                new StyleProfileFrameSourceResult.Loaded([]));
    }

    private sealed class SuccessfulReferenceAnalyzer : IStyleReferenceAnalyzer
    {
        public Task<StyleReferenceAnalysisResult> AnalyzeAsync(
            StyleReferenceAnalysisRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<StyleReferenceAnalysisResult>(new StyleReferenceAnalysisResult.Succeeded(CreateLocalAnalysis()));
    }

    private sealed class SuccessfulVisionProvider(CaptionAppearance? appearance = null) : IStyleVisionProvider
    {
        public Task<StyleVisionCostEstimate> EstimateCostAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new StyleVisionCostEstimate(0m, "test", "test-model"));

        public Task<StyleVisionResult> AnalyzeAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<StyleVisionResult>(new StyleVisionResult.Succeeded(
                new StyleVisionProviderAnalysis(
                    new StyleVisionProviderCategory("Center", 1m),
                    new StyleVisionProviderCategory("Cool", 1m),
                    new StyleVisionProviderCategory("Dissolve", 1m),
                    new StyleVisionProviderCategory("ProductReveal", 1m), appearance),
                new StyleVisionUsage(1, 0, 1, 1, 0m)));
    }

    private sealed class RecordingStructureAnalyzer(
        List<string> calls,
        string? referenceSha256 = null) : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken)
        {
            calls.Add("mimic");
            return Task.FromResult<ReferenceStyleStructureResult>(new ReferenceStyleStructureResult.Succeeded(
                new ReferenceStyleAnalysis(
                    new ReferenceMediaMetadata(6_000, 360, 640, new(30, 1)),
                    [
                        new ReferenceStyleShot(0m, 0.5m, ReferenceMotionCategory.Pan),
                        new ReferenceStyleShot(0.5m, 1m, ReferenceMotionCategory.Static)
                    ],
                    StyleMetric.Known(120m, 1m),
                    new ReferenceCaptionAvailability(
                        ReferenceCaptionAvailabilityStatus.Unavailable,
                        ReferenceCaptionUnavailableReason.WindowsOcrUnavailable)),
                new ReferenceStyleStructureProvenance(
                    "0.4.0",
                    new string('b', 40),
                    new string('c', 64),
                    referenceSha256 ?? new string('a', 64))));
        }
    }

    private sealed class FailedStructureAnalyzer(List<string> calls) : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken)
        {
            calls.Add("mimic");
            return Task.FromResult<ReferenceStyleStructureResult>(new ReferenceStyleStructureResult.Failed(
                "analysis.mimic_output_invalid",
                "invalid measured timeline"));
        }
    }

    private sealed class UnknownStructureAnalyzer(List<string> calls) : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken)
        {
            calls.Add("mimic");
            return Task.FromResult<ReferenceStyleStructureResult>(new ReferenceStyleStructureResult.UnknownResult(
                "analysis.mimic_unknown_result",
                "Manual reconciliation is required."));
        }
    }

    private sealed class RecordingVisionProvider(List<string> calls) : IStyleVisionProvider
    {
        public int AnalyzeCallCount { get; private set; }

        public Task<StyleVisionCostEstimate> EstimateCostAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken)
        {
            calls.Add("vision-estimate");
            return Task.FromResult(new StyleVisionCostEstimate(0m, "test", "test-model"));
        }

        public Task<StyleVisionResult> AnalyzeAsync(
            StyleVisionRequest request,
            CancellationToken cancellationToken)
        {
            AnalyzeCallCount++;
            calls.Add("vision");
            throw new InvalidOperationException("Vision analysis must not be called after Mimic failure.");
        }
    }

    private sealed class EmptyAttemptStore : IStyleVisionAttemptStore
    {
        public Task<StyleVisionCostLedger> GetLedgerAsync(Guid intakeSessionId, CancellationToken cancellationToken) =>
            Task.FromResult(new StyleVisionCostLedger(StyleVisionCostLedgerState.Known, 0m, false));

        public Task SaveAsync(StyleVisionAttemptRecord attempt, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class EmptyApprovalStore : IStyleVisionApprovalStore
    {
        public Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken) =>
            Task.FromResult<StyleVisionApproval?>(null);

        public Task<StyleVisionApproval> SavePendingAsync(
            Guid intakeSessionId,
            long telegramUserId,
            decimal estimatedCostUsd,
            decimal accumulatedActualCostUsd,
            decimal limitUsd,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> ResolveAsync(
            Guid intakeSessionId,
            long telegramUserId,
            int version,
            StyleVisionApprovalDecision decision,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingPublisher(
        List<string> calls,
        StyleProfileArtifactPublicationResult result) : IStyleProfileArtifactPublisher
    {
        public Task<StyleProfileArtifactPublicationResult> PublishAsync(
            Guid sessionId,
            long telegramUserId,
            StyleProfile profile,
            ArtifactId referenceArtifactId,
            CancellationToken cancellationToken)
        {
            calls.Add("publisher");
            return Task.FromResult(result);
        }
    }

    private sealed class RecordingStore(List<string> calls) : IStyleProfileStore
    {
        public int PublishCallCount { get; private set; }

        public Task<PublishStyleProfileRevisionResult> PublishAsync(
            Guid sessionId,
            long telegramUserId,
            StyleProfile profile,
            ArtifactId analysisArtifactId,
            CancellationToken cancellationToken)
        {
            PublishCallCount++;
            calls.Add("store");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            StoredStyleProfile stored = new(profile.Id, telegramUserId, "Test", "TEST", now);
            StoredStyleProfileRevision revision = new(profile, ArtifactId.New(), analysisArtifactId, now);
            ActiveStyleProfileSelection selection = new(telegramUserId, profile.Id, profile.RevisionId, now);
            return Task.FromResult<PublishStyleProfileRevisionResult>(
                new PublishStyleProfileRevisionResult.Created(stored, revision, selection));
        }

        public Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StartStyleProfileIntakeResult> StartIntakeAsync(Guid sessionId, long telegramUserId, long telegramChatId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(Guid sessionId, long telegramUserId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(Guid sessionId, long telegramUserId, ArtifactId referenceArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(Guid sessionId, long telegramUserId, string errorCode, string errorMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(Guid sessionId, long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredStyleProfileRevision?> GetRevisionAsync(long telegramUserId, StyleProfileRevisionId revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ActiveStyleProfileSelection?> GetActiveAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SetActiveStyleProfileResult> SetActiveAsync(long telegramUserId, StyleProfileRevisionId? revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
