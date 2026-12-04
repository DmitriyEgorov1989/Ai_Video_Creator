using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.UnitTests.StyleProfiles;

public sealed class StyleProfileUseCaseTests
{
    private const long UserId = 123;

    [Fact]
    public async Task ActivatePassesValidRevisionToStore()
    {
        StyleProfileRevisionId revisionId = StyleProfileRevisionId.New();
        ActiveStyleProfileSelection selection = new(
            UserId,
            StyleProfileId.New(),
            revisionId,
            DateTimeOffset.UtcNow);
        StubStyleProfileStore store = new()
        {
            SetActiveResult = new SetActiveStyleProfileResult.Applied(selection)
        };

        ActivateStyleProfileResult result = await new ActivateStyleProfileUseCase(store).ExecuteAsync(
            new ActivateStyleProfileCommand(UserId, revisionId),
            CancellationToken.None);

        ActivateStyleProfileResult.Applied applied = Assert.IsType<ActivateStyleProfileResult.Applied>(result);
        Assert.Equal(selection, applied.Selection);
        Assert.Equal(revisionId, store.ActivatedRevisionId);
    }

    [Fact]
    public async Task ActivateRejectsEmptyRevisionBeforeStoreCall()
    {
        StubStyleProfileStore store = new();

        ActivateStyleProfileResult result = await new ActivateStyleProfileUseCase(store).ExecuteAsync(
            new ActivateStyleProfileCommand(UserId, default),
            CancellationToken.None);

        ActivateStyleProfileResult.Invalid invalid = Assert.IsType<ActivateStyleProfileResult.Invalid>(result);
        Assert.Equal(ActivateStyleProfileErrorCode.InvalidRevisionId, invalid.ErrorCode);
        Assert.Null(store.ActivatedRevisionId);
    }

    [Fact]
    public async Task ActivateRejectsInvalidUserBeforeStoreCall()
    {
        StubStyleProfileStore store = new();

        ActivateStyleProfileResult result = await new ActivateStyleProfileUseCase(store).ExecuteAsync(
            new ActivateStyleProfileCommand(0, StyleProfileRevisionId.New()),
            CancellationToken.None);

        ActivateStyleProfileResult.Invalid invalid = Assert.IsType<ActivateStyleProfileResult.Invalid>(result);
        Assert.Equal(ActivateStyleProfileErrorCode.InvalidTelegramUserId, invalid.ErrorCode);
        Assert.Null(store.ActivatedRevisionId);
    }

    [Fact]
    public async Task ListReturnsPublishedLibraryItems()
    {
        StyleProfileLibraryItem item = new(StyleProfileId.New(), StyleProfileRevisionId.New(), "Test");
        StubStyleProfileStore store = new() { Library = [item] };

        ListStyleProfilesResult result = await new ListStyleProfilesUseCase(store).ExecuteAsync(
            new ListStyleProfilesQuery(UserId),
            CancellationToken.None);

        ListStyleProfilesResult.Succeeded succeeded = Assert.IsType<ListStyleProfilesResult.Succeeded>(result);
        Assert.Equal([item], succeeded.Profiles);
    }

    [Fact]
    public async Task ListRejectsInvalidUserBeforeStoreCall()
    {
        StubStyleProfileStore store = new();

        ListStyleProfilesResult result = await new ListStyleProfilesUseCase(store).ExecuteAsync(
            new ListStyleProfilesQuery(0),
            CancellationToken.None);

        Assert.IsType<ListStyleProfilesResult.InvalidTelegramUserId>(result);
        Assert.Equal(0, store.ListLibraryCallCount);
    }

    [Fact]
    public async Task GetActiveReturnsCurrentSelection()
    {
        ActiveStyleProfileSelection selection = new(
            UserId,
            StyleProfileId.New(),
            StyleProfileRevisionId.New(),
            DateTimeOffset.UtcNow);
        StubStyleProfileStore store = new() { ActiveSelection = selection };

        GetActiveStyleProfileResult result = await new GetActiveStyleProfileUseCase(store).ExecuteAsync(
            new GetActiveStyleProfileQuery(UserId),
            CancellationToken.None);

        GetActiveStyleProfileResult.Succeeded succeeded = Assert.IsType<GetActiveStyleProfileResult.Succeeded>(result);
        Assert.Equal(selection, succeeded.Selection);
    }

    [Fact]
    public async Task GetActiveRejectsInvalidUserBeforeStoreCall()
    {
        StubStyleProfileStore store = new();

        GetActiveStyleProfileResult result = await new GetActiveStyleProfileUseCase(store).ExecuteAsync(
            new GetActiveStyleProfileQuery(-1),
            CancellationToken.None);

        Assert.IsType<GetActiveStyleProfileResult.InvalidTelegramUserId>(result);
        Assert.Equal(0, store.GetActiveCallCount);
    }

    [Theory]
    [InlineData(StyleVisionApprovalDecision.Approve, StyleVisionApprovalStatus.Approved)]
    [InlineData(StyleVisionApprovalDecision.Reject, StyleVisionApprovalStatus.Rejected)]
    public async Task ApprovalAppliesDecisionAndReturnsResolvedSnapshot(
        StyleVisionApprovalDecision decision,
        StyleVisionApprovalStatus expectedStatus)
    {
        Guid sessionId = Guid.NewGuid();
        StubStyleVisionApprovalStore store = new(CreateApproval(sessionId));
        StyleVisionApprovalUseCase useCase = new(store);
        StyleVisionApprovalCommand command = new(sessionId, UserId, 1, decision);

        StyleVisionApprovalUseCaseResult first = await useCase.ExecuteAsync(command, CancellationToken.None);
        StyleVisionApprovalUseCaseResult second = await useCase.ExecuteAsync(command, CancellationToken.None);

        StyleVisionApprovalUseCaseResult.Applied applied = Assert.IsType<StyleVisionApprovalUseCaseResult.Applied>(first);
        StyleVisionApprovalUseCaseResult.AlreadyApplied repeated = Assert.IsType<StyleVisionApprovalUseCaseResult.AlreadyApplied>(second);
        Assert.Equal(expectedStatus, applied.Approval.Status);
        Assert.Equal(applied.Approval, repeated.Approval);
    }

    [Fact]
    public async Task ApprovalRejectsInvalidSessionBeforeStoreCall()
    {
        StubStyleVisionApprovalStore store = new(null);

        StyleVisionApprovalUseCaseResult result = await new StyleVisionApprovalUseCase(store).ExecuteAsync(
            new StyleVisionApprovalCommand(Guid.Empty, UserId, 1, StyleVisionApprovalDecision.Approve),
            CancellationToken.None);

        StyleVisionApprovalUseCaseResult.Invalid invalid = Assert.IsType<StyleVisionApprovalUseCaseResult.Invalid>(result);
        Assert.Equal(StyleVisionApprovalErrorCode.InvalidIntakeSessionId, invalid.ErrorCode);
        Assert.Equal(0, store.ResolveCallCount);
    }

    [Theory]
    [InlineData(0, 1, StyleVisionApprovalDecision.Approve, StyleVisionApprovalErrorCode.InvalidTelegramUserId)]
    [InlineData(UserId, 0, StyleVisionApprovalDecision.Approve, StyleVisionApprovalErrorCode.InvalidVersion)]
    [InlineData(UserId, 1, (StyleVisionApprovalDecision)99, StyleVisionApprovalErrorCode.InvalidDecision)]
    public async Task ApprovalRejectsInvalidValuesBeforeStoreCall(
        long userId,
        int version,
        StyleVisionApprovalDecision decision,
        StyleVisionApprovalErrorCode expectedError)
    {
        StubStyleVisionApprovalStore store = new(null);

        StyleVisionApprovalUseCaseResult result = await new StyleVisionApprovalUseCase(store).ExecuteAsync(
            new StyleVisionApprovalCommand(Guid.NewGuid(), userId, version, decision),
            CancellationToken.None);

        StyleVisionApprovalUseCaseResult.Invalid invalid = Assert.IsType<StyleVisionApprovalUseCaseResult.Invalid>(result);
        Assert.Equal(expectedError, invalid.ErrorCode);
        Assert.Equal(0, store.ResolveCallCount);
    }

    [Fact]
    public async Task ApprovalReturnsAlreadyResolvedForOppositeRepeatedDecision()
    {
        Guid sessionId = Guid.NewGuid();
        StubStyleVisionApprovalStore store = new(CreateApproval(sessionId));
        StyleVisionApprovalUseCase useCase = new(store);

        await useCase.ExecuteAsync(
            new StyleVisionApprovalCommand(sessionId, UserId, 1, StyleVisionApprovalDecision.Approve),
            CancellationToken.None);
        StyleVisionApprovalUseCaseResult result = await useCase.ExecuteAsync(
            new StyleVisionApprovalCommand(sessionId, UserId, 1, StyleVisionApprovalDecision.Reject),
            CancellationToken.None);

        StyleVisionApprovalUseCaseResult.AlreadyResolved resolved =
            Assert.IsType<StyleVisionApprovalUseCaseResult.AlreadyResolved>(result);
        Assert.Equal(StyleVisionApprovalStatus.Approved, resolved.Approval.Status);
    }

    [Fact]
    public async Task ApprovalDoesNotExposeAnotherOwnersSnapshot()
    {
        Guid sessionId = Guid.NewGuid();
        StyleVisionApproval approval = CreateApproval(sessionId) with { TelegramUserId = UserId + 1 };
        StubStyleVisionApprovalStore store = new(approval);

        StyleVisionApprovalUseCaseResult result = await new StyleVisionApprovalUseCase(store).ExecuteAsync(
            new StyleVisionApprovalCommand(sessionId, UserId, 1, StyleVisionApprovalDecision.Approve),
            CancellationToken.None);

        Assert.IsType<StyleVisionApprovalUseCaseResult.Forbidden>(result);
    }

    private static StyleVisionApproval CreateApproval(Guid sessionId) => new(
        Guid.NewGuid(),
        sessionId,
        UserId,
        1,
        0.02m,
        0m,
        0.01m,
        StyleVisionApprovalStatus.Pending,
        DateTimeOffset.UtcNow,
        null);

    private sealed class StubStyleVisionApprovalStore(StyleVisionApproval? approval) : IStyleVisionApprovalStore
    {
        private StyleVisionApproval? current = approval;

        public int ResolveCallCount { get; private set; }

        public Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken) =>
            Task.FromResult(current);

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
            CancellationToken cancellationToken)
        {
            ResolveCallCount++;
            if (current is not { Status: StyleVisionApprovalStatus.Pending }
                || current.IntakeSessionId != intakeSessionId
                || current.TelegramUserId != telegramUserId
                || current.Version != version)
            {
                return Task.FromResult(false);
            }

            current = current with
            {
                Status = decision == StyleVisionApprovalDecision.Approve
                    ? StyleVisionApprovalStatus.Approved
                    : StyleVisionApprovalStatus.Rejected,
                DecidedAt = DateTimeOffset.UtcNow
            };
            return Task.FromResult(true);
        }
    }

    private sealed class StubStyleProfileStore : IStyleProfileStore
    {
        public IReadOnlyList<StyleProfileLibraryItem> Library { get; init; } = [];
        public ActiveStyleProfileSelection? ActiveSelection { get; init; }
        public SetActiveStyleProfileResult SetActiveResult { get; init; } = new SetActiveStyleProfileResult.RevisionNotFound();
        public StyleProfileRevisionId? ActivatedRevisionId { get; private set; }
        public int ListLibraryCallCount { get; private set; }
        public int GetActiveCallCount { get; private set; }

        public Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(long telegramUserId, CancellationToken cancellationToken)
        {
            ListLibraryCallCount++;
            return Task.FromResult(Library);
        }

        public Task<ActiveStyleProfileSelection?> GetActiveAsync(long telegramUserId, CancellationToken cancellationToken)
        {
            GetActiveCallCount++;
            return Task.FromResult(ActiveSelection);
        }

        public Task<SetActiveStyleProfileResult> SetActiveAsync(
            long telegramUserId,
            StyleProfileRevisionId? revisionId,
            CancellationToken cancellationToken)
        {
            ActivatedRevisionId = revisionId;
            return Task.FromResult(SetActiveResult);
        }

        public Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StartStyleProfileIntakeResult> StartIntakeAsync(Guid sessionId, long telegramUserId, long telegramChatId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(Guid sessionId, long telegramUserId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(Guid sessionId, long telegramUserId, ArtifactId referenceArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PublishStyleProfileRevisionResult> PublishAsync(Guid sessionId, long telegramUserId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(Guid sessionId, long telegramUserId, string errorCode, string errorMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(Guid sessionId, long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredStyleProfileRevision?> GetRevisionAsync(long telegramUserId, StyleProfileRevisionId revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
