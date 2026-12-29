using Microsoft.Extensions.Logging.Abstractions;
using VideoFactory.Bot.Telegram;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.Bot.Tests.Telegram;

public sealed class StyleProfileCreationWorkerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevisionCompletionReportsApproximateOrUnavailableCaptionStyle(bool hasAppearance)
    {
        StoredStyleProfile profile = new(StyleProfileId.New(), 123, "Test", "TEST", DateTimeOffset.UtcNow);
        StoredStyleProfileRevision old = CreateRevision(profile.Id);
        StyleProfile source = new(old.Profile.Id, old.Profile.RevisionId, old.Profile.Pacing, old.Profile.Speech,
            old.Profile.Visual, old.Profile.Captions, new TransitionStyleProfile(new(TransitionKind.Cut, 1m)), old.Profile.Audio,
            old.Profile.Provenance, new ReferenceStyleAnalysis(new(3_000, 360, 640, new(30, 1)),
                [new(0m, 1m, ReferenceMotionCategory.Static)], StyleMetric.Unknown(),
                new(ReferenceCaptionAvailabilityStatus.Unavailable, ReferenceCaptionUnavailableReason.WindowsOcrUnavailable)));
        CaptionAppearance? appearance = hasAppearance ? new(new(0.1m, 0.6m, 0.8m, 0.2m, 0.04m, CaptionWeight.Bold,
            "#FFFFFF", "#000000", 0m, CaptionBorder.None, CaptionCasing.AsSpoken, CaptionAnimationKind.None, 1),
            CaptionFontPreset.Inter, CaptionHighlightKind.None, "#FFFF00", 0m, 0.9m, true) : null;
        StoredStyleProfileRevision revision = old with { Profile = new StyleProfile(source, StyleProfileRevisionId.New(), appearance) };
        WorkerStore store = new(CreateIntake(StyleProfileIntakeStatus.Analyzing) with { BaseRevisionId = source.RevisionId });
        CapturingResponder responder = new();
        StubWorker worker = new(store, responder, new CreateStyleProfileResult.Created(profile, revision,
            new ActiveStyleProfileSelection(123, profile.Id, revision.Profile.RevisionId, DateTimeOffset.UtcNow)));

        await worker.RunOnceAsync(CancellationToken.None);

        string message = Assert.Single(responder.Messages);
        Assert.StartsWith("Шаблон обновлён и выбран.", message, StringComparison.Ordinal);
        Assert.Contains(hasAppearance ? "приблизительно" : "не распознано", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunOnceCreatesOnlyAnalyzingIntakeAndReportsSuccess()
    {
        WorkerStore store = new(
            CreateIntake(StyleProfileIntakeStatus.AwaitingReferenceVideo),
            CreateIntake(StyleProfileIntakeStatus.Analyzing));
        CapturingResponder responder = new();
        StoredStyleProfile profile = new(StyleProfileId.New(), 123, "Test", "TEST", DateTimeOffset.UtcNow);
        StoredStyleProfileRevision revision = CreateRevision(profile.Id);
        ActiveStyleProfileSelection selection = new(123, profile.Id, revision.Profile.RevisionId, DateTimeOffset.UtcNow);
        StubWorker worker = new(
            store,
            responder,
            new CreateStyleProfileResult.Created(profile, revision, selection));

        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Single(worker.Commands);
        Assert.Equal(StyleProfileIntakeStatus.Analyzing, store.Intakes.Single(x => x.SessionId == worker.Commands[0].SessionId).Status);
        Assert.Equal("Шаблон создан и выбран.", Assert.Single(responder.Messages));
        Assert.Equal(0, store.SetActiveCalls);
    }

    [Fact]
    public async Task RunOnceFailsIntakeWithoutExposingDiagnostic()
    {
        WorkerStore store = new(CreateIntake(StyleProfileIntakeStatus.Analyzing));
        CapturingResponder responder = new();
        StubWorker worker = new(
            store,
            responder,
            new CreateStyleProfileResult.Failed("style_profile.private_code", "provider diagnostic"));

        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, store.FailCalls);
        Assert.Equal("Не удалось создать шаблон. Попробуйте ещё раз.", Assert.Single(responder.Messages));
        Assert.DoesNotContain("private", responder.Messages[0], StringComparison.Ordinal);
        Assert.Equal(0, store.SetActiveCalls);
    }

    [Fact]
    public async Task RunOnceSendsCostApprovalButtonsOnlyOnceForSameVersion()
    {
        StyleProfileIntakeSession intake = CreateIntake(StyleProfileIntakeStatus.Analyzing);
        WorkerStore store = new(intake);
        CapturingResponder responder = new();
        StubWorker worker = new(
            store,
            responder,
            new CreateStyleProfileResult.CostApprovalRequired(
                new StyleVisionCostEstimate(0.02m, "provider", "model"),
                0.01m,
                0.015m,
                2),
            new ApprovalStore(intake.SessionId, 2, StyleVisionApprovalStatus.Pending));

        await worker.RunOnceAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        TelegramReply reply = Assert.Single(responder.Replies);
        TelegramInlineButton[] buttons = reply.InlineKeyboard!.SelectMany(row => row).ToArray();
        Assert.Contains(buttons, button => button.CallbackData == $"style-profile-cost:{intake.SessionId:N}:2:approve");
        Assert.Contains(buttons, button => button.CallbackData == $"style-profile-cost:{intake.SessionId:N}:2:reject");
        Assert.Contains("$0.02", reply.Text, StringComparison.Ordinal);
        Assert.Single(worker.Commands);
    }

    [Fact]
    public async Task RunOnceCancelsIntakeWithoutChangingActiveProfile()
    {
        WorkerStore store = new(CreateIntake(StyleProfileIntakeStatus.Analyzing));
        StubWorker worker = new(
            store,
            new CapturingResponder(),
            new CreateStyleProfileResult.Cancelled("style_profile.cancelled", "cancelled"));

        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, store.CancelCalls);
        Assert.Equal(0, store.SetActiveCalls);
    }

    [Fact]
    public async Task UnknownResultKeepsIntakeRecoverableAndNotifiesOnlyOnce()
    {
        WorkerStore store = new(CreateIntake(StyleProfileIntakeStatus.Analyzing));
        CapturingResponder responder = new();
        StubWorker worker = new(
            store,
            responder,
            new CreateStyleProfileResult.UnknownResult(
                "analysis.mimic_unknown_result",
                "provider diagnostic"));

        await worker.RunOnceAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(StyleProfileIntakeStatus.Analyzing, Assert.Single(store.Intakes).Status);
        Assert.Equal(0, store.FailCalls);
        Assert.Equal(0, store.CancelCalls);
        Assert.Equal(
            "Результат анализа шаблона неизвестен. Автоматический повтор остановлен; требуется ручная проверка.",
            Assert.Single(responder.Messages));
        Assert.DoesNotContain("provider", responder.Messages[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedApprovalNotificationIsRetriedOnNextPollingPass()
    {
        StyleProfileIntakeSession intake = CreateIntake(StyleProfileIntakeStatus.Analyzing);
        WorkerStore store = new(intake);
        FailingOnceResponder responder = new();
        StubWorker worker = new(
            store,
            responder,
            new CreateStyleProfileResult.CostApprovalRequired(
                new StyleVisionCostEstimate(0.02m, "provider", "model"), 0m, 0.01m, 1),
            new ApprovalStore(intake.SessionId, 1, StyleVisionApprovalStatus.Pending));

        await worker.RunOnceAsync(CancellationToken.None);
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, worker.Commands.Count);
        Assert.Single(responder.Replies);
    }

    [Fact]
    public async Task RejectedApprovalIsRecoveredAsCancellationBeforeAnalysis()
    {
        StyleProfileIntakeSession intake = CreateIntake(StyleProfileIntakeStatus.Analyzing);
        WorkerStore store = new(intake);
        StubWorker worker = new(
            store,
            new CapturingResponder(),
            new CreateStyleProfileResult.Failed("unexpected", "unexpected"),
            new ApprovalStore(intake.SessionId, 1, StyleVisionApprovalStatus.Rejected));

        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Empty(worker.Commands);
        Assert.Equal(1, store.CancelCalls);
        Assert.Equal(0, store.FailCalls);
    }

    private static StyleProfileIntakeSession CreateIntake(StyleProfileIntakeStatus status) => new(
        Guid.NewGuid(), 123, 456, status, "Test", "TEST", ArtifactId.New(), null, null, null,
        null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static StoredStyleProfileRevision CreateRevision(StyleProfileId profileId)
    {
        StyleProfile profile = new(
            profileId,
            StyleProfileRevisionId.New(),
            new PacingStyleProfile(
                StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown(),
                StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
            new SpeechStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown()),
            new VisualStyleProfile(
                new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
                new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
                new StyleCategory<PaletteStyle>(PaletteStyle.Unknown, 0m),
                new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
            new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
            new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m)),
            new AudioStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown()),
            [new StyleProfileProvenance("test", "1", new string('a', 64))]);
        return new StoredStyleProfileRevision(profile, ArtifactId.New(), ArtifactId.New(), DateTimeOffset.UtcNow);
    }

    private sealed class StubWorker(
        IStyleProfileStore store,
        ITelegramResponder responder,
        CreateStyleProfileResult result,
        IStyleVisionApprovalStore? approvalStore = null)
        : StyleProfileCreationWorker(
            store, responder, NullLogger<StyleProfileCreationWorker>.Instance, approvalStore)
    {
        public List<CreateStyleProfileCommand> Commands { get; } = [];

        protected override Task<CreateStyleProfileResult> ExecuteCreationAsync(
            CreateStyleProfileCommand command,
            CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(result);
        }
    }

    private sealed class ApprovalStore(
        Guid sessionId,
        int version,
        StyleVisionApprovalStatus status) : IStyleVisionApprovalStore
    {
        private readonly StyleVisionApproval approval = new(
            Guid.NewGuid(), sessionId, 123, version, 0.02m, 0.01m, 0.015m,
            status, DateTimeOffset.UtcNow,
            status == StyleVisionApprovalStatus.Pending ? null : DateTimeOffset.UtcNow);

        public Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken) =>
            Task.FromResult<StyleVisionApproval?>(intakeSessionId == sessionId ? approval : null);

        public Task<StyleVisionApproval> SavePendingAsync(
            Guid intakeSessionId, long telegramUserId, decimal estimatedCostUsd,
            decimal accumulatedActualCostUsd, decimal limitUsd, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ResolveAsync(
            Guid intakeSessionId, long telegramUserId, int approvalVersion,
            StyleVisionApprovalDecision decision, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FailingOnceResponder : ITelegramResponder
    {
        private bool failed;
        public List<TelegramReply> Replies { get; } = [];

        public Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task SendAsync(long chatId, TelegramReply reply, CancellationToken cancellationToken)
        {
            if (!failed)
            {
                failed = true;
                throw new IOException("Telegram unavailable.");
            }
            Replies.Add(reply);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingResponder : ITelegramResponder
    {
        public List<string> Messages { get; } = [];
        public List<TelegramReply> Replies { get; } = [];

        public Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken)
        {
            Messages.Add(text);
            return Task.CompletedTask;
        }

        public Task SendAsync(long chatId, TelegramReply reply, CancellationToken cancellationToken)
        {
            Replies.Add(reply);
            Messages.Add(reply.Text);
            return Task.CompletedTask;
        }
    }

    private sealed class WorkerStore(params StyleProfileIntakeSession[] intakes) : IStyleProfileStore
    {
        public IReadOnlyList<StyleProfileIntakeSession> Intakes { get; } = intakes;
        public int FailCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public int SetActiveCalls { get; private set; }

        public Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Intakes);

        public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(Guid sessionId, long telegramUserId, string errorCode, string errorMessage, CancellationToken cancellationToken)
        {
            FailCalls++;
            return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Updated(
                Intakes.Single(x => x.SessionId == sessionId) with { Status = StyleProfileIntakeStatus.Failed }));
        }

        public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(Guid sessionId, long telegramUserId, CancellationToken cancellationToken)
        {
            CancelCalls++;
            return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Updated(
                Intakes.Single(x => x.SessionId == sessionId) with { Status = StyleProfileIntakeStatus.Cancelled }));
        }

        public Task<SetActiveStyleProfileResult> SetActiveAsync(long telegramUserId, StyleProfileRevisionId? revisionId, CancellationToken cancellationToken)
        {
            SetActiveCalls++;
            throw new InvalidOperationException("Worker must not change the active profile directly.");
        }

        public Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StartStyleProfileIntakeResult> StartIntakeAsync(Guid sessionId, long telegramUserId, long telegramChatId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(Guid sessionId, long telegramUserId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(Guid sessionId, long telegramUserId, ArtifactId referenceArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PublishStyleProfileRevisionResult> PublishAsync(Guid sessionId, long telegramUserId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredStyleProfileRevision?> GetRevisionAsync(long telegramUserId, StyleProfileRevisionId revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ActiveStyleProfileSelection?> GetActiveAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
