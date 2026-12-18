using VideoFactory.Bot.Configuration;
using VideoFactory.Bot.Telegram;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Jobs.Cancellation;
using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Security.Cryptography;
using VideoFactory.VideoProduction.Application.Variants;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.Bot.Tests.Telegram;

public sealed class TelegramUpdateHandlerTests
{
    [Fact]
    public async Task TemplatesOpensProfileLibraryWithoutReplacingProductionInstruction()
    {
        FakePersistentIntakeStore intake = new();
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            intake,
            responder);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "Шаблоны", null) { UpdateId = 10 },
            CancellationToken.None);

        Assert.Null(intake.Instruction);
        TelegramReply reply = Assert.Single(responder.Replies);
        Assert.Contains(
            reply.InlineKeyboard!.SelectMany(row => row),
            button => button.Text.Contains("Без шаблона", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddedTemplateNameDoesNotBecomeProductionInstruction()
    {
        FakePersistentIntakeStore intake = new();
        FakeStyleProfileStore profiles = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            intake,
            new FakeResponder(),
            styleProfileStore: profiles);

        await handler.HandleAsync(
            new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"),
            CancellationToken.None);
        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "Динамичный обзор", null) { UpdateId = 11 },
            CancellationToken.None);

        Assert.Null(intake.Instruction);
        Assert.Equal("Динамичный обзор", profiles.OpenIntake?.Name);
        Assert.Equal(StyleProfileIntakeStatus.AwaitingReferenceVideo, profiles.OpenIntake?.Status);
    }

    [Fact]
    public async Task TemplateAcceptsOneReferenceWithoutAddingProductionSource()
    {
        FakeDownloader downloader = new();
        FakePersistentIntakeStore intake = new();
        FakeStyleProfileStore profiles = new();
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions { MaxInputFileBytes = 1_000 },
            downloader,
            new FakeArtifactStore(),
            intake,
            responder,
            styleProfileStore: profiles);
        await handler.HandleAsync(new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"), CancellationToken.None);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, "Обзор", null), CancellationToken.None);
        TelegramMediaInput media = new("file", "unique", 100, "video/mp4", "reference.mp4");

        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, null, media) { UpdateId = 12 }, CancellationToken.None);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, null, media) { UpdateId = 13 }, CancellationToken.None);

        Assert.Equal(StyleProfileIntakeStatus.Analyzing, profiles.OpenIntake?.Status);
        Assert.NotNull(profiles.OpenIntake?.ReferenceArtifactId);
        Assert.Empty(intake.AcceptedArtifacts);
        Assert.Equal(1, downloader.DownloadCalls);
        Assert.Contains("Эталон принят. Создаю шаблон.", responder.Messages);
    }

    [Fact]
    public async Task CancelStopsTemplateIntakeWithoutChangingActiveProfile()
    {
        FakePersistentIntakeStore intake = new();
        FakeStyleProfileStore profiles = new();
        StyleProfileLibraryItem published = new(StyleProfileId.New(), StyleProfileRevisionId.New(), "Опубликованный");
        profiles.Library.Add(published);
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            intake,
            new FakeResponder(),
            styleProfileStore: profiles);
        await handler.HandleAsync(
            new TelegramCallbackQuery(123456789, 123456789, $"style-profile:select:{published.RevisionId.Value:N}"),
            CancellationToken.None);
        await handler.HandleAsync(new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"), CancellationToken.None);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "/cancel", null) { UpdateId = 14 },
            CancellationToken.None);

        Assert.Null(profiles.OpenIntake);
        Assert.Equal(published.RevisionId, profiles.Active?.RevisionId);
        Assert.Equal(0, intake.CancelCalls);
    }

    [Fact]
    public async Task TemplateLibraryMarksActiveProfileAndCanDisableIt()
    {
        FakeStyleProfileStore profiles = new();
        StyleProfileLibraryItem published = new(StyleProfileId.New(), StyleProfileRevisionId.New(), "Чистый стиль");
        profiles.Library.Add(published);
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            styleProfileStore: profiles);
        await handler.HandleAsync(
            new TelegramCallbackQuery(123456789, 123456789, $"style-profile:select:{published.RevisionId.Value:N}"),
            CancellationToken.None);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "Шаблоны", null),
            CancellationToken.None);

        TelegramReply library = Assert.Single(responder.Replies);
        TelegramInlineButton[] buttons = library.InlineKeyboard!.SelectMany(row => row).ToArray();
        Assert.Contains(buttons, button => button.Text == "✓ Чистый стиль");
        Assert.Contains(buttons, button => button.Text == "Без шаблона");

        await handler.HandleAsync(
            new TelegramCallbackQuery(123456789, 123456789, "style-profile:none"),
            CancellationToken.None);

        Assert.Null(profiles.Active);
    }

    [Fact]
    public async Task StartShowsPersistentActionsIncludingTextDoneButton()
    {
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "/start", null),
            CancellationToken.None);

        TelegramReply reply = Assert.Single(responder.Replies);
        string[] actions = reply.ReplyKeyboard!.SelectMany(row => row).ToArray();
        Assert.Contains("Шаблоны", actions);
        Assert.Contains("/done", actions);
        Assert.Contains("/cancel", actions);
    }

    [Fact]
    public async Task UnauthorizedUserCannotDownloadPendingTemplateReference()
    {
        FakeDownloader downloader = new();
        FakeStyleProfileStore profiles = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            downloader,
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            new FakeResponder(),
            styleProfileStore: profiles);
        await handler.HandleAsync(new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"), CancellationToken.None);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, "Эталон", null), CancellationToken.None);

        await handler.HandleAsync(
            new TelegramUpdate(
                987654321,
                987654321,
                null,
                new TelegramMediaInput("file", "unique", 100, "video/mp4", "reference.mp4")),
            CancellationToken.None);

        Assert.Equal(0, downloader.DownloadCalls);
        Assert.Equal(StyleProfileIntakeStatus.AwaitingReferenceVideo, profiles.OpenIntake?.Status);
    }

    [Fact]
    public async Task RestoredTemplateStepRoutesNextVideoAsReference()
    {
        StyleProfileIntakeSession restored = new(
            Guid.NewGuid(),
            123456789,
            123456789,
            StyleProfileIntakeStatus.AwaitingReferenceVideo,
            "После перезапуска",
            "ПОСЛЕ ПЕРЕЗАПУСКА",
            null,
            null,
            null,
            null,
            null,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        FakeStyleProfileStore profiles = new(restored);
        FakePersistentIntakeStore production = new();
        TelegramUpdateHandler restartedHandler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            production,
            new FakeResponder(),
            styleProfileStore: profiles);

        await restartedHandler.HandleAsync(
            new TelegramUpdate(
                123456789,
                123456789,
                null,
                new TelegramMediaInput("file", "unique", 100, "video/mp4", "reference.mp4")),
            CancellationToken.None);

        Assert.Equal(StyleProfileIntakeStatus.Analyzing, profiles.OpenIntake?.Status);
        Assert.Empty(production.AcceptedArtifacts);
    }

    [Fact]
    public async Task DoneStillCompletesProductionWhileTemplateIntakeIsOpen()
    {
        FakePersistentIntakeStore production = new();
        FakeStyleProfileStore profiles = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            production,
            new FakeResponder(),
            styleProfileStore: profiles);
        await handler.HandleAsync(
            new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"),
            CancellationToken.None);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "/done", null) { UpdateId = 20 },
            CancellationToken.None);

        Assert.Equal(1, production.CompleteCalls);
        Assert.Equal(StyleProfileIntakeStatus.AwaitingName, profiles.OpenIntake?.Status);
    }

    [Fact]
    public async Task RepeatedAddTemplateCallbackReportsCurrentStep()
    {
        FakeStyleProfileStore profiles = new();
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            styleProfileStore: profiles);
        await handler.HandleAsync(new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"), CancellationToken.None);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, "Текущий", null), CancellationToken.None);

        await handler.HandleAsync(new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"), CancellationToken.None);

        Assert.Contains("эталонное видео", responder.Messages.Last(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StyleProfileCostApprovalCallbackIsIdempotentAndDoesNotExposeTechnicalCodes()
    {
        Guid sessionId = Guid.NewGuid();
        FakeStyleVisionApprovalStore approvalStore = new(sessionId, 123456789, 3);
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            styleVisionApprovalUseCase: new StyleVisionApprovalUseCase(approvalStore));
        TelegramCallbackQuery callback = new(
            123456789,
            123456789,
            $"style-profile-cost:{sessionId:N}:3:approve");

        TelegramCallbackResult first = await handler.HandleAsync(callback, CancellationToken.None);
        TelegramCallbackResult repeated = await handler.HandleAsync(callback, CancellationToken.None);

        Assert.Equal(TelegramCallbackResult.Applied, first);
        Assert.Equal(TelegramCallbackResult.Applied, repeated);
        Assert.Equal(StyleVisionApprovalStatus.Approved, approvalStore.Approval.Status);
        Assert.All(responder.Messages, message => Assert.DoesNotContain("style_", message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task StyleProfileCostRejectCallbackCancelsIntakeWithoutChangingActiveProfile()
    {
        Guid sessionId = Guid.NewGuid();
        StyleProfileIntakeSession intake = new(
            sessionId, 123456789, 123456789, StyleProfileIntakeStatus.Analyzing,
            "Test", "TEST", ArtifactId.New(), null, null, null, null, null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        FakeStyleProfileStore profiles = new(intake);
        FakeStyleVisionApprovalStore approvalStore = new(sessionId, 123456789, 1);
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            styleProfileStore: profiles,
            styleVisionApprovalUseCase: new StyleVisionApprovalUseCase(approvalStore));

        TelegramCallbackResult result = await handler.HandleAsync(
            new TelegramCallbackQuery(
                123456789, 123456789, $"style-profile-cost:{sessionId:N}:1:reject"),
            CancellationToken.None);

        Assert.Equal(TelegramCallbackResult.Applied, result);
        Assert.Null(profiles.OpenIntake);
        Assert.Null(profiles.Active);
        Assert.Equal("Создание шаблона отменено.", Assert.Single(responder.Messages));
    }

    [Fact]
    public async Task StyleProfileRejectionsUseFixedSafeMessages()
    {
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            styleProfileStore: new RejectingStyleProfileStore("style_profile.secret_code"));

        await handler.HandleAsync(
            new TelegramCallbackQuery(123456789, 123456789, "style-profile:add"),
            CancellationToken.None);

        Assert.DoesNotContain("style_profile.secret_code", Assert.Single(responder.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupRecoveryDeletesOnlyReturnedPathsInsideWorkspace()
    {
        string root = Path.Combine(Path.GetTempPath(), $"telegram-recovery-{Guid.NewGuid():N}");
        string outside = Path.Combine(Path.GetTempPath(), $"telegram-outside-{Guid.NewGuid():N}.tmp");
        string inside = Path.Combine(root, "jobs", "intake", "pending.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        await File.WriteAllBytesAsync(inside, [1]);
        await File.WriteAllBytesAsync(outside, [2]);
        try
        {
            FakePersistentIntakeStore intake = new()
            {
                RecoveryPaths = ["jobs/intake/pending.tmp", Path.GetRelativePath(root, outside)]
            };
            TelegramIntakeRecoveryService service = new(intake, root);

            await service.StartAsync(CancellationToken.None);

            Assert.False(File.Exists(inside));
            Assert.True(File.Exists(outside));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task TwoVideosAndInstructionWaitForDoneBeforeCompletingIntake()
    {
        FakeDownloader downloader = new();
        FakePersistentIntakeStore intake = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions { MaxInputFileBytes = 524_288_000 },
            downloader,
            new FakeArtifactStore(),
            intake,
            new FakeResponder());

        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, null,
            new TelegramMediaInput("file-a", "unique-a", 100, "video/mp4", "a.mp4")) { UpdateId = 10 }, CancellationToken.None);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, null,
            new TelegramMediaInput("file-b", "unique-b", 100, "video/mp4", "b.mp4")) { UpdateId = 20 }, CancellationToken.None);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, "Собери обзор", null) { UpdateId = 30 }, CancellationToken.None);

        Assert.Equal(0, intake.CompleteCalls);
        Assert.Equal(2, intake.AcceptedArtifacts.Count);

        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, "/done", null) { UpdateId = 40 }, CancellationToken.None);

        Assert.Equal(1, intake.CompleteCalls);
    }

    [Fact]
    public async Task DownloadFailureReleasesPersistentReservation()
    {
        FakePersistentIntakeStore intake = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions { MaxInputFileBytes = 524_288_000 },
            new RejectingDownloader(),
            new FakeArtifactStore(),
            intake,
            new FakeResponder());

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, null,
                new TelegramMediaInput("file-a", "unique-a", 100, "video/mp4", "a.mp4")) { UpdateId = 10 },
            CancellationToken.None);

        Assert.Equal(1, intake.FailureCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedDownloadedVideoIsDeletedFromWorkspace(bool artifactRegistrationRejected)
    {
        string root = Path.Combine(Path.GetTempPath(), $"telegram-rejected-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            FileCreatingDownloader downloader = new(root);
            FakePersistentIntakeStore intake = new() { RejectAcceptance = !artifactRegistrationRejected };
            TelegramUpdateHandler handler = new(
                new TelegramOptions { AllowedUserId = 123456789 },
                new LimitsOptions { MaxInputFileBytes = 1_000 },
                downloader,
                new FakeArtifactStore(artifactRegistrationRejected ? "registration rejected" : null),
                intake,
                new FakeResponder(),
                workspaceRoot: root);

            await handler.HandleAsync(
                new TelegramUpdate(123456789, 123456789, null,
                    new TelegramMediaInput("file", "unique", 100, "video/mp4", "video.mp4")) { UpdateId = 10 },
                CancellationToken.None);

            Assert.NotNull(downloader.DownloadedPath);
            Assert.False(File.Exists(downloader.DownloadedPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("auto", RequestedReelsStyle.Auto)]
    [InlineData("expert-clean", RequestedReelsStyle.ExpertClean)]
    [InlineData("dynamic-viral", RequestedReelsStyle.DynamicViral)]
    [InlineData("cinematic", RequestedReelsStyle.Cinematic)]
    [InlineData("premium-ads", RequestedReelsStyle.PremiumAds)]
    public async Task StyleCommandMapsEverySupportedName(string name, RequestedReelsStyle expected)
    {
        FakePersistentIntakeStore intake = new();
        TelegramUpdateHandler handler = CreateHandler(new FakeDownloader(), intake);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, $"/style {name}", null) { UpdateId = 10 },
            CancellationToken.None);

        Assert.Equal(expected, intake.Style);
    }

    [Theory]
    [InlineData("4", null)]
    [InlineData("5", 5)]
    [InlineData("60", 60)]
    [InlineData("61", null)]
    [InlineData("fast", null)]
    public async Task DurationCommandAcceptsOnlyIntegerFromFiveToSixty(string value, int? expected)
    {
        FakePersistentIntakeStore intake = new();
        TelegramUpdateHandler handler = CreateHandler(new FakeDownloader(), intake);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, $"/duration {value}", null) { UpdateId = 10 },
            CancellationToken.None);

        Assert.Equal(expected, intake.DurationSeconds);
    }

    [Fact]
    public async Task IntegrationDiagnosticsAndUserContentNeverEnterLogs()
    {
        const string sensitive = "synthetic-token private-comment private-transcript";
        CaptureLogger logger = new();
        TelegramUpdateHandler handler = new(new TelegramOptions { AllowedUserId = 123456789 }, new LimitsOptions(),
            new FakeDownloader(), new FakeArtifactStore(sensitive),
            new FakePersistentIntakeStore(), new FakeResponder(), logger);
        await handler.HandleAsync(new TelegramUpdate(123456789, 123456789, null,
            new TelegramMediaInput("file", null, 100, "video/mp4", "video.mp4")), CancellationToken.None);
        Assert.NotEmpty(logger.Messages);
        Assert.All(logger.Messages, text =>
        {
            Assert.DoesNotContain("synthetic-token", text);
            Assert.DoesNotContain("private-comment", text);
            Assert.DoesNotContain("private-transcript", text);
        });
    }

    private sealed class CaptureLogger : ILogger<TelegramUpdateHandler>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + exception);
    }

    [Theory]
    [InlineData("application/octet-stream", "video.mp4")]
    [InlineData("video/unknown", "video.mp4")]
    [InlineData(null, "video.mp4")]
    [InlineData("video/mp4", "../../video.mp4")]
    [InlineData("video/mp4", "C:\\outside.mp4")]
    [InlineData("video/mp4", "video.exe")]
    public async Task UntrustedMediaIsRejectedBeforeDownload(string? mime, string name)
    {
        FakeDownloader downloader = new();
        await CreateHandler(downloader).HandleAsync(new TelegramUpdate(123456789, 123456789, null,
            new TelegramMediaInput("file", null, 100, mime, name)), CancellationToken.None);
        Assert.Equal(0, downloader.DownloadCalls);
    }

    [Fact]
    public async Task UnauthorizedUserCannotTriggerFileDownload()
    {
        FakeDownloader downloader = new();
        TelegramUpdateHandler handler = CreateHandler(downloader);

        await handler.HandleAsync(
            new TelegramUpdate(
                987654321,
                987654321,
                null,
                new TelegramMediaInput("telegram-file", "unique-file", 10_000, "video/mp4", "video.mp4")),
            CancellationToken.None);

        Assert.Equal(0, downloader.DownloadCalls);
    }

    [Fact]
    public async Task AllowedUserCompletesIntakeOnlyAfterVideoInstructionAndDone()
    {
        FakeDownloader downloader = new();
        FakePersistentIntakeStore intake = new();
        TelegramUpdateHandler handler = CreateHandler(downloader, intake);

        await handler.HandleAsync(
            new TelegramUpdate(
                123456789,
                123456789,
                null,
                new TelegramMediaInput("telegram-file", "unique-file", 10_000, "video/mp4", "video.mp4")) { UpdateId = 1 },
            CancellationToken.None);

        Assert.Equal(1, downloader.DownloadCalls);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "  ", null),
            CancellationToken.None);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "Сделай динамично", null) { UpdateId = 2 },
            CancellationToken.None);

        Assert.Equal("Сделай динамично", intake.Instruction);
        Assert.Equal(0, intake.CompleteCalls);

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "/done", null) { UpdateId = 3 },
            CancellationToken.None);

        Assert.Equal(1, intake.CompleteCalls);
    }

    [Fact]
    public async Task OversizedVideoIsRejectedBeforeDownload()
    {
        FakeDownloader downloader = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions { MaxInputFileBytes = 100 },
            downloader,
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            new FakeResponder());

        await handler.HandleAsync(
            new TelegramUpdate(
                123456789,
                123456789,
                null,
                new TelegramMediaInput("telegram-file", null, 101, "video/mp4", "video.mp4")),
            CancellationToken.None);

        Assert.Equal(0, downloader.DownloadCalls);
    }

    [Fact]
    public async Task CancelClearsPendingVideoAndPreventsJobCreation()
    {
        FakePersistentIntakeStore intake = new();
        TelegramUpdateHandler handler = CreateHandler(new FakeDownloader(), intake);

        await handler.HandleAsync(
            new TelegramUpdate(
                123456789,
                123456789,
                null,
                new TelegramMediaInput("telegram-file", "unique-file", 10_000, "video/mp4", "video.mp4")),
            CancellationToken.None);
        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "/cancel", null),
            CancellationToken.None);
        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "Комментарий после отмены", null),
            CancellationToken.None);

        Assert.Equal(1, intake.CancelCalls);
        Assert.Equal(0, intake.CompleteCalls);
    }

    [Fact]
    public async Task CancelDeletesOnlyReturnedFilesInsideWorkspace()
    {
        string root = Path.Combine(Path.GetTempPath(), $"telegram-cancel-{Guid.NewGuid():N}");
        string inside = Path.Combine(root, "jobs", "intake", "accepted.bin");
        string outside = Path.Combine(Path.GetTempPath(), $"telegram-cancel-outside-{Guid.NewGuid():N}.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(inside)!);
        await File.WriteAllBytesAsync(inside, [1]);
        await File.WriteAllBytesAsync(outside, [2]);
        try
        {
            FakePersistentIntakeStore intake = new()
            {
                CancellationPaths = ["jobs/intake/accepted.bin", Path.GetRelativePath(root, outside)]
            };
            TelegramUpdateHandler handler = new(
                new TelegramOptions { AllowedUserId = 123456789 },
                new LimitsOptions(),
                new FakeDownloader(),
                new FakeArtifactStore(),
                intake,
                new FakeResponder(),
                workspaceRoot: root);

            await handler.HandleAsync(
                new TelegramUpdate(123456789, 123456789, "/cancel", null),
                CancellationToken.None);

            Assert.False(File.Exists(inside));
            Assert.True(File.Exists(outside));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            File.Delete(outside);
        }
    }

    [Fact]
    public async Task CancelJobCommandRequestsCancellationForActiveProductionJob()
    {
        JobCreationRecord job = new(
            JobId.New(),
            VariantId.New(),
            new JobRequest(ArtifactId.New(), "comment", ProductionMode.Fast, new ProductionSettings(null, true, false)),
            JobProgress.Restore(JobStatus.Running, ProductionStage.Rendering, ProductionMode.Fast, ProductionMode.Fast, null),
            null)
        {
            TelegramUserId = 123456789
        };
        FakeCancellationCoordinator coordinator = new();
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            cancelJobUseCase: new CancelJobUseCase(new FakeCancellationStore(job), coordinator));

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, "/cancel-job", null),
            CancellationToken.None);

        Assert.Equal(job.JobId, coordinator.CancelledJobId);
        Assert.Contains("запрошена", responder.Messages.Single());
    }

    [Fact]
    public async Task ResendCommandSendsCompletedJobWithoutRenderHost()
    {
        string path = Path.Combine(Path.GetTempPath(), $"telegram-resend-{Guid.NewGuid():N}.mp4");
        await File.WriteAllBytesAsync(path, [4, 5, 6]);
        try
        {
            JobId jobId = JobId.New();
            JobCreationRecord job = new(
                jobId,
                VariantId.New(),
                new JobRequest(ArtifactId.New(), "comment", ProductionMode.Fast, new ProductionSettings(null, true, false)),
                JobProgress.Restore(JobStatus.Completed, ProductionStage.Delivery, ProductionMode.Fast, ProductionMode.Fast, null),
                null)
            {
                TelegramUserId = 123456789
            };
            FakeResponder responder = new();
            TelegramUpdateHandler handler = new(
                new TelegramOptions { AllowedUserId = 123456789 },
                new LimitsOptions(),
                new FakeDownloader(),
                new FakeArtifactStore(),
                new FakePersistentIntakeStore(),
                responder,
                repeatDeliveryUseCase: new RepeatDeliveryUseCase(
                    new RepeatStateStore(job),
                    new RepeatArtifactSource(path),
                    new RepeatDelivery(),
                    new RepeatRequestStore(),
                    new RepeatReceiptStore()));

            await handler.HandleAsync(
                new TelegramUpdate(123456789, 123456789, $"/resend {jobId}", null) { UpdateId = 77 },
                CancellationToken.None);

            Assert.Contains("отправлен повторно", responder.Messages.Single());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ResendWithUnknownPreviousResultRequiresOwnerReconciliation()
    {
        JobCreationRecord job = new(
            JobId.New(),
            VariantId.New(),
            new JobRequest(ArtifactId.New(), "comment", ProductionMode.Fast, new ProductionSettings(null, true, false)),
            JobProgress.Restore(JobStatus.Completed, ProductionStage.Delivery, ProductionMode.Fast, ProductionMode.Fast, null),
            null)
        {
            TelegramUserId = 123456789
        };
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            repeatDeliveryUseCase: new RepeatDeliveryUseCase(
                new RepeatStateStore(job),
                new RepeatArtifactSource("unused"),
                new RepeatDelivery(),
                new RepeatRequestStore(pending: true),
                new RepeatReceiptStore()));

        await handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, $"/resend {job.JobId}", null) { UpdateId = 77 },
            CancellationToken.None);

        Assert.Equal(
            "Статус предыдущей доставки неясен: Telegram мог принять ролик. Повторная отправка заблокирована; требуется ручная проверка владельцем.",
            responder.Messages.Single());
    }

    [Fact]
    public async Task RemountCommandCreatesAlternativeVariantFromCompletedJob()
    {
        JobCreationRecord job = new(
            JobId.New(),
            VariantId.New(),
            new JobRequest(ArtifactId.New(), "comment", ProductionMode.Fast, new ProductionSettings(null, true, false)),
            JobProgress.Restore(JobStatus.Completed, ProductionStage.Delivery, ProductionMode.Fast, ProductionMode.Fast, null),
            RevisionId.New())
        {
            TelegramUserId = 123456789
        };
        FakeVariantChangeStore store = new();
        FakeResponder responder = new();
        TelegramUpdateHandler handler = new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions(),
            new FakeDownloader(),
            new FakeArtifactStore(),
            new FakePersistentIntakeStore(),
            responder,
            variantChangeUseCase: new RequestVariantChangeUseCase(store),
            jobStateStore: new RepeatStateStore(job));

        await handler.HandleAsync(
            new TelegramUpdate(
                123456789,
                123456789,
                $"/remount {job.JobId} Сделай короче и начни со второго фрагмента",
                null)
            {
                UpdateId = 88
            },
            CancellationToken.None);

        Assert.Equal(job.VariantId, store.Command?.SourceVariantId);
        Assert.Equal("telegram:88", store.Command?.RequestKey);
        Assert.Contains("альтернативный вариант", responder.Messages.Single());
    }

    private static TelegramUpdateHandler CreateHandler(
        FakeDownloader downloader,
        FakePersistentIntakeStore? intake = null) =>
        new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions { MaxInputFileBytes = 524_288_000 },
            downloader,
            new FakeArtifactStore(),
            intake ?? new FakePersistentIntakeStore(),
            new FakeResponder());

    private sealed class FakeDownloader : ITelegramFileDownloader
    {
        public int DownloadCalls { get; private set; }

        public Task<TelegramDownloadResult> DownloadAsync(
            TelegramMediaInput input,
            string relativePath,
            long reservedBytes,
            Func<long, CancellationToken, Task<long?>> tryExpandReservation,
            CancellationToken cancellationToken)
        {
            DownloadCalls++;
            return Task.FromResult<TelegramDownloadResult>(new TelegramDownloadResult.Succeeded(new TelegramDownloadedFile(
                "jobs/source/video.mp4",
                "hash",
                input.SizeBytes ?? 0)));
        }
    }

    private sealed class FakeStyleProfileStore(StyleProfileIntakeSession? restored = null) : IStyleProfileStore
    {
        public StyleProfileIntakeSession? OpenIntake { get; private set; } = restored;
        public ActiveStyleProfileSelection? Active { get; private set; }
        public List<StyleProfileLibraryItem> Library { get; } = [];

        public Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(long telegramUserId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StoredStyleProfile>>([]);

        public Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(long telegramUserId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StyleProfileLibraryItem>>(Library);

        public Task<StartStyleProfileIntakeResult> StartIntakeAsync(Guid sessionId, long telegramUserId, long telegramChatId, CancellationToken cancellationToken)
        {
            if (OpenIntake is not null)
                return Task.FromResult<StartStyleProfileIntakeResult>(new StartStyleProfileIntakeResult.Conflict(OpenIntake));
            OpenIntake = CreateIntake(sessionId, telegramUserId, telegramChatId, StyleProfileIntakeStatus.AwaitingName);
            return Task.FromResult<StartStyleProfileIntakeResult>(new StartStyleProfileIntakeResult.Started(OpenIntake));
        }

        public Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(Guid sessionId, long telegramUserId, string name, CancellationToken cancellationToken)
        {
            if (OpenIntake is null || OpenIntake.SessionId != sessionId)
                return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.NotFound());
            OpenIntake = OpenIntake with
            {
                Status = StyleProfileIntakeStatus.AwaitingReferenceVideo,
                Name = name,
                NormalizedName = name.ToUpperInvariant()
            };
            return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Updated(OpenIntake));
        }

        public Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(Guid sessionId, long telegramUserId, ArtifactId referenceArtifactId, CancellationToken cancellationToken)
        {
            if (OpenIntake is null || OpenIntake.Status != StyleProfileIntakeStatus.AwaitingReferenceVideo)
                return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Conflict(OpenIntake!));
            OpenIntake = OpenIntake with { Status = StyleProfileIntakeStatus.Analyzing, ReferenceArtifactId = referenceArtifactId };
            return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Updated(OpenIntake));
        }

        public Task<PublishStyleProfileRevisionResult> PublishAsync(Guid sessionId, long telegramUserId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(Guid sessionId, long telegramUserId, string errorCode, string errorMessage, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(Guid sessionId, long telegramUserId, CancellationToken cancellationToken)
        {
            StyleProfileIntakeSession current = OpenIntake!;
            OpenIntake = null;
            return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Updated(
                current with { Status = StyleProfileIntakeStatus.Cancelled }));
        }

        public Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(long telegramUserId, CancellationToken cancellationToken) =>
            Task.FromResult(OpenIntake);

        public Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StyleProfileIntakeSession>>(OpenIntake is null ? [] : [OpenIntake]);

        public Task<StoredStyleProfileRevision?> GetRevisionAsync(long telegramUserId, StyleProfileRevisionId revisionId, CancellationToken cancellationToken) =>
            Task.FromResult<StoredStyleProfileRevision?>(null);

        public Task<ActiveStyleProfileSelection?> GetActiveAsync(long telegramUserId, CancellationToken cancellationToken) =>
            Task.FromResult(Active);

        public Task<SetActiveStyleProfileResult> SetActiveAsync(long telegramUserId, StyleProfileRevisionId? revisionId, CancellationToken cancellationToken)
        {
            if (revisionId is null)
            {
                Active = null;
                return Task.FromResult<SetActiveStyleProfileResult>(new SetActiveStyleProfileResult.Applied(null));
            }
            StyleProfileLibraryItem? item = Library.SingleOrDefault(candidate => candidate.RevisionId == revisionId.Value);
            if (item is null)
                return Task.FromResult<SetActiveStyleProfileResult>(new SetActiveStyleProfileResult.RevisionNotFound());
            Active = new ActiveStyleProfileSelection(telegramUserId, item.ProfileId, item.RevisionId, DateTimeOffset.UtcNow);
            return Task.FromResult<SetActiveStyleProfileResult>(new SetActiveStyleProfileResult.Applied(Active));
        }

        private static StyleProfileIntakeSession CreateIntake(
            Guid sessionId,
            long userId,
            long chatId,
            StyleProfileIntakeStatus status) =>
            new(sessionId, userId, chatId, status, null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private sealed class RejectingStyleProfileStore(string code) : IStyleProfileStore
    {
        public Task<StartStyleProfileIntakeResult> StartIntakeAsync(Guid sessionId, long telegramUserId, long telegramChatId, CancellationToken cancellationToken) =>
            Task.FromResult<StartStyleProfileIntakeResult>(new StartStyleProfileIntakeResult.Rejected(code, "diagnostic"));

        public Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(Guid sessionId, long telegramUserId, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(Guid sessionId, long telegramUserId, ArtifactId referenceArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PublishStyleProfileRevisionResult> PublishAsync(Guid sessionId, long telegramUserId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(Guid sessionId, long telegramUserId, string errorCode, string errorMessage, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(Guid sessionId, long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredStyleProfileRevision?> GetRevisionAsync(long telegramUserId, StyleProfileRevisionId revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ActiveStyleProfileSelection?> GetActiveAsync(long telegramUserId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<SetActiveStyleProfileResult> SetActiveAsync(long telegramUserId, StyleProfileRevisionId? revisionId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeStyleVisionApprovalStore(Guid sessionId, long userId, int version) : IStyleVisionApprovalStore
    {
        public StyleVisionApproval Approval { get; private set; } = new(
            Guid.NewGuid(), sessionId, userId, version, 0.02m, 0m, 0.01m,
            StyleVisionApprovalStatus.Pending, DateTimeOffset.UtcNow, null);

        public Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken) =>
            Task.FromResult<StyleVisionApproval?>(Approval);

        public Task<StyleVisionApproval> SavePendingAsync(Guid intakeSessionId, long telegramUserId, decimal estimatedCostUsd, decimal accumulatedActualCostUsd, decimal limitUsd, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ResolveAsync(Guid intakeSessionId, long telegramUserId, int approvalVersion, StyleVisionApprovalDecision decision, CancellationToken cancellationToken)
        {
            if (Approval.IntakeSessionId != intakeSessionId || Approval.TelegramUserId != telegramUserId
                || Approval.Version != approvalVersion || Approval.Status != StyleVisionApprovalStatus.Pending)
                return Task.FromResult(false);
            Approval = Approval with
            {
                Status = decision == StyleVisionApprovalDecision.Approve
                    ? StyleVisionApprovalStatus.Approved
                    : StyleVisionApprovalStatus.Rejected,
                DecidedAt = DateTimeOffset.UtcNow
            };
            return Task.FromResult(true);
        }
    }

    private sealed class FakeVariantChangeStore : IVariantChangeStore
    {
        public RequestVariantChangeCommand? Command { get; private set; }

        public Task<RequestVariantChangeResult> RequestAsync(
            RequestVariantChangeCommand command,
            VariantId newVariantId,
            CancellationToken cancellationToken)
        {
            Command = command;
            return Task.FromResult<RequestVariantChangeResult>(
                new RequestVariantChangeResult.Succeeded(newVariantId, WasCreated: true));
        }
    }

    private sealed class FakeArtifactStore(string? rejection = null) : IArtifactStore
    {
        public Task<ArtifactRecord?> GetAsync(
            ArtifactId artifactId,
            CancellationToken cancellationToken) =>
            Task.FromResult<ArtifactRecord?>(null);

        public Task<ArtifactRegistrationResult> RegisterAsync(
            ArtifactRecord record,
            CancellationToken cancellationToken) =>
            Task.FromResult<ArtifactRegistrationResult>(
                rejection is null ? new ArtifactRegistrationResult.Created(record) : new ArtifactRegistrationResult.Rejected(rejection));

        public Task<ArtifactRecord?> FindLatestAsync(
            JobId jobId,
            string artifactType,
            CancellationToken cancellationToken) =>
            Task.FromResult<ArtifactRecord?>(null);

        public Task<IReadOnlyList<ArtifactRecord>> ListAsync(
            JobId jobId,
            string artifactType,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ArtifactRecord>>([]);
    }

    private sealed class FakeResponder : ITelegramResponder
    {
        public List<string> Messages { get; } = [];
        public List<TelegramReply> Replies { get; } = [];

        public Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken) =>
            Capture(text);

        public Task SendAsync(long chatId, TelegramReply reply, CancellationToken cancellationToken)
        {
            Replies.Add(reply);
            return Capture(reply.Text);
        }

        private Task Capture(string text)
        {
            Messages.Add(text);
            return Task.CompletedTask;
        }
    }

    private sealed class RejectingDownloader : ITelegramFileDownloader
    {
        public Task<TelegramDownloadResult> DownloadAsync(
            TelegramMediaInput input,
            string relativePath,
            long reservedBytes,
            Func<long, CancellationToken, Task<long?>> tryExpandReservation,
            CancellationToken cancellationToken) =>
            Task.FromResult<TelegramDownloadResult>(
                new TelegramDownloadResult.Rejected("telegram.download_failed", "Download failed."));
    }

    private sealed class FileCreatingDownloader(string workspaceRoot) : ITelegramFileDownloader
    {
        public string? DownloadedPath { get; private set; }

        public async Task<TelegramDownloadResult> DownloadAsync(
            TelegramMediaInput input,
            string relativePath,
            long reservedBytes,
            Func<long, CancellationToken, Task<long?>> tryExpandReservation,
            CancellationToken cancellationToken)
        {
            DownloadedPath = Path.Combine(workspaceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(DownloadedPath)!);
            await File.WriteAllBytesAsync(DownloadedPath, [1], cancellationToken);
            return new TelegramDownloadResult.Succeeded(
                new TelegramDownloadedFile(relativePath, "hash", 1, 1_000_000));
        }
    }

    private sealed class FakePersistentIntakeStore : VideoFactory.VideoProduction.Application.TelegramIntake.ITelegramIntakeStore
    {
        private readonly Guid sessionId = Guid.NewGuid();

        public List<ArtifactId> AcceptedArtifacts { get; } = [];
        public int CompleteCalls { get; private set; }
        public int FailureCalls { get; private set; }
        public int CancelCalls { get; private set; }
        public RequestedReelsStyle? Style { get; private set; }
        public int? DurationSeconds { get; private set; }
        public ImmutableArray<string> RecoveryPaths { get; init; } = [];
        public ImmutableArray<string> CancellationPaths { get; init; } = [];
        public bool RejectAcceptance { get; init; }
        public string? Instruction { get; private set; }

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeReservationResult> ReserveAsync(
            VideoFactory.VideoProduction.Application.TelegramIntake.IntakeReservation request,
            CancellationToken cancellationToken) =>
            Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeReservationResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeReservationResult.Reserved(
                    sessionId,
                    request.DeclaredSizeBytes ?? request.MaximumFileBytes));

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeAcceptanceResult> AcceptAsync(
            VideoFactory.VideoProduction.Application.TelegramIntake.IntakeAcceptance request,
            CancellationToken cancellationToken)
        {
            AcceptedArtifacts.Add(request.ArtifactId);
            if (RejectAcceptance)
            {
                return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeAcceptanceResult>(
                    new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeAcceptanceResult.Rejected(
                        "intake.rejected",
                        "Rejected."));
            }
            return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeAcceptanceResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeAcceptanceResult.Accepted());
        }

        public Task FailAsync(Guid sessionId, long messageId, string errorCode, CancellationToken cancellationToken)
        {
            FailureCalls++;
            return Task.CompletedTask;
        }

        public Task<long?> TryExpandReservationAsync(Guid sessionId, long messageId, long requiredBytes, CancellationToken cancellationToken) =>
            Task.FromResult<long?>(requiredBytes);

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult> SetInstructionAsync(long userId, long chatId, string instruction, CancellationToken cancellationToken)
        {
            Instruction = instruction;
            return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult.Updated(
                    CreateSession(userId, chatId)));
        }

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult> SetStyleAsync(long userId, long chatId, RequestedReelsStyle style, CancellationToken cancellationToken)
        {
            Style = style;
            return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult.Updated(
                    CreateSession(userId, chatId)));
        }

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult> SetDurationAsync(long userId, long chatId, int durationSeconds, CancellationToken cancellationToken)
        {
            DurationSeconds = durationSeconds;
            return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeSessionUpdateResult.Updated(
                    CreateSession(userId, chatId)));
        }

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.PendingRecoveryResult> RecoverPendingAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new VideoFactory.VideoProduction.Application.TelegramIntake.PendingRecoveryResult(RecoveryPaths));

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCompletionResult> CompleteAsync(
            VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCompletion completion,
            CancellationToken cancellationToken)
        {
            CompleteCalls++;
            return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCompletionResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCompletionResult.Created(JobId.New(), VariantId.New()));
        }

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCancellationResult> CancelAsync(long userId, long chatId, CancellationToken cancellationToken)
        {
            CancelCalls++;
            return Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCancellationResult>(
                new VideoFactory.VideoProduction.Application.TelegramIntake.IntakeCancellationResult.Cancelled(CancellationPaths));
        }

        public Task<VideoFactory.VideoProduction.Application.TelegramIntake.TelegramIntakeSession?> GetOpenAsync(long userId, long chatId, CancellationToken cancellationToken) =>
            Task.FromResult<VideoFactory.VideoProduction.Application.TelegramIntake.TelegramIntakeSession?>(null);

        private VideoFactory.VideoProduction.Application.TelegramIntake.TelegramIntakeSession CreateSession(long userId, long chatId) =>
            new(
                sessionId,
                userId,
                chatId,
                VideoFactory.VideoProduction.Application.TelegramIntake.TelegramIntakeSessionStatus.Open,
                Instruction,
                Style ?? RequestedReelsStyle.Auto,
                DurationSeconds,
                [],
                null);
    }

    private sealed class FakeCancellationStore(JobCreationRecord job) : IJobCancellationStore
    {
        public Task<JobCreationRecord?> FindActiveAsync(long telegramUserId, CancellationToken cancellationToken) =>
            Task.FromResult<JobCreationRecord?>(job);

        public Task<bool> RequestAsync(JobCancellationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<bool> IsRequestedAsync(JobId jobId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class FakeCancellationCoordinator : IJobCancellationCoordinator
    {
        public JobId? CancelledJobId { get; private set; }

        public CancellationToken Register(JobId jobId, CancellationToken hostToken) => hostToken;

        public void Cancel(JobId jobId) => CancelledJobId = jobId;

        public void Unregister(JobId jobId) { }
    }

    private sealed class RepeatStateStore(JobCreationRecord job) : IJobStateStore
    {
        public Task<JobCreationRecord?> GetAsync(JobId jobId, CancellationToken cancellationToken) =>
            Task.FromResult<JobCreationRecord?>(job);

        public Task<JobStateTransitionResult> TryTransitionAsync(JobId jobId, JobStatus expectedStatus, ProductionStage expectedStage, JobProgress nextProgress, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class RepeatArtifactSource(string path) : IRepeatDeliveryArtifactSource
    {
        public Task<RepeatDeliveryArtifactResult> GetVerifiedAsync(JobCreationRecord job, CancellationToken cancellationToken) =>
            Task.FromResult<RepeatDeliveryArtifactResult>(new RepeatDeliveryArtifactResult.Succeeded(new RepeatDeliveryArtifact(ArtifactId.New(), path)));
    }

    private sealed class RepeatDelivery : IVideoDelivery
    {
        public Task<VideoDeliveryResult> SendAsync(VideoDeliveryRequest request, CancellationToken cancellationToken)
        {
            byte[] bytes = File.ReadAllBytes(request.FilePath);
            return Task.FromResult(VideoDeliveryResult.Succeeded(
                "message-1", Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.LongLength));
        }
    }

    private sealed class RepeatRequestStore(bool pending = false) : IRepeatDeliveryRequestStore
    {
        public Task<RepeatDeliveryRequestStart?> FindAsync(long telegramUpdateId, CancellationToken cancellationToken) =>
            Task.FromResult<RepeatDeliveryRequestStart?>(
                pending ? new RepeatDeliveryRequestStart.Pending() : null);

        public Task<RepeatDeliveryRequestStart> TryStartAsync(RepeatDeliveryCommand command, CancellationToken cancellationToken) =>
            Task.FromResult<RepeatDeliveryRequestStart>(new RepeatDeliveryRequestStart.Started());

        public Task CompleteAsync(long requestId, DeliveryReceipt receipt, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RepeatReceiptStore : IDeliveryReceiptStore
    {
        public Task<DeliveryIntentStart> TryStartAsync(DeliveryIntent intent, CancellationToken cancellationToken) =>
            Task.FromResult<DeliveryIntentStart>(new DeliveryIntentStart.Started());

        public Task<DeliveryIntentStart> TryStartRepeatAsync(DeliveryIntent intent, CancellationToken cancellationToken) =>
            Task.FromResult<DeliveryIntentStart>(new DeliveryIntentStart.Started());

        public Task CompleteAsync(DeliveryReceipt receipt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<DeliveryReconciliationResult> ReconcileAsync(
            DeliveryReconciliation reconciliation,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AppendAsync(DeliveryReceipt receipt, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<bool> HasSucceededAsync(JobId jobId, VariantId variantId, ArtifactId artifactId, long recipientId, CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public Task<bool> HasUncertainAsync(JobId jobId, VariantId variantId, ArtifactId artifactId, long recipientId, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }
}
