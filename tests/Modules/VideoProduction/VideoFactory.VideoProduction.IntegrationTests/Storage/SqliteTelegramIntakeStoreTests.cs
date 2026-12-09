using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Application.TelegramIntake;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Storage;

public sealed class SqliteTelegramIntakeStoreTests
{
    [Fact]
    public async Task FailedDownloadReleasesPendingReservation()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        IntakeReservationResult.Reserved failed = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(
                new IntakeReservation(123, 123, 10, "failed", 524_288_000, 524_288_000, "intake/failed.tmp"),
                CancellationToken.None));

        await store.FailAsync(failed.SessionId, 10, "telegram.download_failed", CancellationToken.None);
        IntakeReservationResult replacement = await store.ReserveAsync(
            new IntakeReservation(123, 123, 20, "replacement", 524_288_000, 524_288_000, "intake/replacement.tmp"),
            CancellationToken.None);

        Assert.IsType<IntakeReservationResult.Reserved>(replacement);
        TelegramIntakeSession session = Assert.IsType<TelegramIntakeSession>(
            await store.GetOpenAsync(123, 123, CancellationToken.None));
        Assert.Equal(TelegramIntakeItemStatus.Failed, session.Items[0].Status);
    }

    [Fact]
    public async Task ReservationExpansionIsPersistedBeforeLargerFileIsAccepted()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        IntakeReservationResult.Reserved reservation = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(
                new IntakeReservation(123, 123, 10, "file", 100, 1_000, "intake/file.tmp"),
                CancellationToken.None));

        long? expanded = await store.TryExpandReservationAsync(
            reservation.SessionId, 10, 200, CancellationToken.None);
        ArtifactId artifact = await RegisterArtifactAsync(database, "expanded.bin");
        IntakeAcceptanceResult accepted = await store.AcceptAsync(
            new IntakeAcceptance(reservation.SessionId, 10, artifact, "expanded", 200, 1_000_000),
            CancellationToken.None);

        Assert.Equal(200, expanded);
        Assert.IsType<IntakeAcceptanceResult.Accepted>(accepted);
    }

    [Fact]
    public async Task DurationQuotaFailureReleasesPendingReservation()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        IntakeReservationResult.Reserved first = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(new IntakeReservation(123, 123, 10, "a", 100, 1_000, "intake/a.tmp"), CancellationToken.None));
        IntakeReservationResult.Reserved second = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(new IntakeReservation(123, 123, 20, "b", 100, 1_000, "intake/b.tmp"), CancellationToken.None));
        ArtifactId firstArtifact = await RegisterArtifactAsync(database, "duration-a.bin");
        ArtifactId secondArtifact = await RegisterArtifactAsync(database, "duration-b.bin");
        await store.AcceptAsync(new IntakeAcceptance(first.SessionId, 10, firstArtifact, "aaa", 100, 590_000_000), CancellationToken.None);

        IntakeAcceptanceResult result = await store.AcceptAsync(
            new IntakeAcceptance(second.SessionId, 20, secondArtifact, "bbb", 100, 20_000_000),
            CancellationToken.None);

        IntakeAcceptanceResult.Rejected rejected = Assert.IsType<IntakeAcceptanceResult.Rejected>(result);
        Assert.Equal("intake.duration_limit_exceeded", rejected.Code);
        TelegramIntakeSession session = Assert.IsType<TelegramIntakeSession>(
            await store.GetOpenAsync(123, 123, CancellationToken.None));
        Assert.Equal(TelegramIntakeItemStatus.Failed, session.Items[1].Status);
        Assert.Null(await new SqliteArtifactStore(database.ConnectionString)
            .GetAsync(secondArtifact, CancellationToken.None));
    }

    [Fact]
    public async Task DuplicateShaIsRejectedAndReservationIsReleased()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        IntakeReservationResult.Reserved first = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(new IntakeReservation(123, 123, 10, "a", 300_000_000, 300_000_000, "intake/a.tmp"), CancellationToken.None));
        IntakeReservationResult.Reserved second = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(new IntakeReservation(123, 123, 20, "b", 200_000_000, 300_000_000, "intake/b.tmp"), CancellationToken.None));
        ArtifactId firstArtifact = await RegisterArtifactAsync(database, "sha-a.bin");
        ArtifactId secondArtifact = await RegisterArtifactAsync(database, "sha-b.bin");
        await store.AcceptAsync(new IntakeAcceptance(first.SessionId, 10, firstArtifact, "same", 300_000_000, 1_000_000), CancellationToken.None);

        IntakeAcceptanceResult duplicate = await store.AcceptAsync(
            new IntakeAcceptance(second.SessionId, 20, secondArtifact, "same", 200_000_000, 1_000_000),
            CancellationToken.None);
        IntakeReservationResult replacement = await store.ReserveAsync(
            new IntakeReservation(123, 123, 30, "c", 200_000_000, 300_000_000, "intake/c.tmp"),
            CancellationToken.None);

        IntakeAcceptanceResult.Rejected rejected = Assert.IsType<IntakeAcceptanceResult.Rejected>(duplicate);
        Assert.Equal("intake.duplicate_content", rejected.Code);
        Assert.IsType<IntakeReservationResult.Reserved>(replacement);
        Assert.Null(await new SqliteArtifactStore(database.ConnectionString)
            .GetAsync(secondArtifact, CancellationToken.None));
    }

    [Fact]
    public async Task CancelClosesSessionAndReturnsPendingTemporaryPathsIdempotently()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        await store.ReserveAsync(
            new IntakeReservation(123, 123, 10, "pending", 100, 1_000, "intake/pending.tmp"),
            CancellationToken.None);

        IntakeCancellationResult.Cancelled cancelled = Assert.IsType<IntakeCancellationResult.Cancelled>(
            await store.CancelAsync(123, 123, CancellationToken.None));
        IntakeCancellationResult.AlreadyClosed repeated = Assert.IsType<IntakeCancellationResult.AlreadyClosed>(
            await store.CancelAsync(123, 123, CancellationToken.None));

        Assert.Equal(["intake/pending.tmp"], cancelled.TemporaryRelativePaths.ToArray());
        Assert.Empty(repeated.TemporaryRelativePaths);
        Assert.Null(await store.GetOpenAsync(123, 123, CancellationToken.None));
    }

    [Fact]
    public async Task CancelReturnsAcceptedFileAndDeletesItsUnownedArtifact()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        IntakeReservationResult.Reserved reservation = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(
                new IntakeReservation(123, 123, 10, "accepted", 100, 1_000, "intake/accepted.tmp"),
                CancellationToken.None));
        ArtifactId artifactId = await RegisterArtifactAsync(database, "accepted.bin");
        Assert.IsType<IntakeAcceptanceResult.Accepted>(await store.AcceptAsync(
            new IntakeAcceptance(reservation.SessionId, 10, artifactId, "accepted", 100, 1_000_000),
            CancellationToken.None));

        IntakeCancellationResult.Cancelled cancelled = Assert.IsType<IntakeCancellationResult.Cancelled>(
            await store.CancelAsync(123, 123, CancellationToken.None));

        Assert.Equal(["jobs/intake/accepted.bin"], cancelled.TemporaryRelativePaths.ToArray());
        Assert.Null(await new SqliteArtifactStore(database.ConnectionString)
            .GetAsync(artifactId, CancellationToken.None));
    }

    [Fact]
    public async Task DoneCreatesOneJobAndRepeatedReceiptReturnsIt()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        await store.SetInstructionAsync(123, 123, "Собери обзор", CancellationToken.None);
        IntakeReservationResult.Reserved first = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(new IntakeReservation(123, 123, 10, "a", 100, 1_000, "intake/a.tmp"), CancellationToken.None));
        IntakeReservationResult.Reserved second = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(new IntakeReservation(123, 123, 20, "b", 100, 1_000, "intake/b.tmp"), CancellationToken.None));
        ArtifactId firstArtifact = await RegisterArtifactAsync(database, "done-a.bin");
        ArtifactId secondArtifact = await RegisterArtifactAsync(database, "done-b.bin");
        await store.AcceptAsync(new IntakeAcceptance(first.SessionId, 10, firstArtifact, "aaa", 100, 10_000_000), CancellationToken.None);
        await store.AcceptAsync(new IntakeAcceptance(second.SessionId, 20, secondArtifact, "bbb", 100, 10_000_000), CancellationToken.None);

        IntakeCompletionResult.Created created = Assert.IsType<IntakeCompletionResult.Created>(
            await store.CompleteAsync(new IntakeCompletion(123, 123, 30), CancellationToken.None));
        IntakeCompletionResult.Existing repeated = Assert.IsType<IntakeCompletionResult.Existing>(
            await store.CompleteAsync(new IntakeCompletion(123, 123, 30), CancellationToken.None));

        Assert.Equal(created.JobId, repeated.JobId);
        Assert.Null(await store.GetOpenAsync(123, 123, CancellationToken.None));
        JobCreationRecord restored = Assert.IsType<JobCreationRecord>(
            await new SqliteJobStateStore(database.ConnectionString)
                .GetAsync(created.JobId, CancellationToken.None));
        Assert.Equal([firstArtifact, secondArtifact], restored.Request.SourceAssetIds.ToArray());
        Assert.Null(restored.StyleProfileRevisionId);
        Assert.Null(restored.StyleProfileFingerprint);
        Assert.Null(restored.StyleProfile);
    }

    [Fact]
    public async Task DonePinsActiveStyleProfileRevisionAfterSelectionChangesAndRestart()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        const long userId = 123;
        SqliteStyleProfileStore styleStore = new(database.ConnectionString);
        StyleProfile firstProfile = await PublishProfileAsync(database, styleStore, userId, "First");
        SqliteTelegramIntakeStore intakeStore = new(database.ConnectionString);
        await intakeStore.SetInstructionAsync(userId, userId, "Собери обзор", CancellationToken.None);
        IntakeReservationResult.Reserved reservation = Assert.IsType<IntakeReservationResult.Reserved>(
            await intakeStore.ReserveAsync(
                new IntakeReservation(userId, userId, 10, "source", 100, 1_000, "intake/source.tmp"),
                CancellationToken.None));
        ArtifactId sourceArtifact = await RegisterArtifactAsync(database, "source.bin");
        await intakeStore.AcceptAsync(
            new IntakeAcceptance(reservation.SessionId, 10, sourceArtifact, "source", 100, 10_000_000),
            CancellationToken.None);

        IntakeCompletionResult.Created created = Assert.IsType<IntakeCompletionResult.Created>(
            await intakeStore.CompleteAsync(new IntakeCompletion(userId, userId, 30), CancellationToken.None));
        await PublishProfileAsync(database, styleStore, userId, "Second");
        IntakeCompletionResult.Existing repeated = Assert.IsType<IntakeCompletionResult.Existing>(
            await intakeStore.CompleteAsync(new IntakeCompletion(userId, userId, 30), CancellationToken.None));
        JobCreationRecord restored = Assert.IsType<JobCreationRecord>(
            await new SqliteJobStateStore(database.ConnectionString)
                .GetAsync(created.JobId, CancellationToken.None));

        Assert.Equal(created.JobId, repeated.JobId);
        Assert.Equal(firstProfile.RevisionId, restored.StyleProfileRevisionId);
        Assert.Equal(firstProfile.Fingerprint, restored.StyleProfileFingerprint);
        Assert.Equal(firstProfile.Id, restored.StyleProfile?.Id);
        Assert.Equal(firstProfile.RevisionId, restored.StyleProfile?.RevisionId);
        Assert.Equal(firstProfile.Fingerprint, restored.StyleProfile?.Fingerprint);
        Assert.Equal(firstProfile.EditingRecipe?.RecipeHash, restored.StyleProfile?.EditingRecipe?.RecipeHash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoneRejectsMissingOrForeignActiveStyleProfileRevision(bool useForeignRevision)
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        const long userId = 123;
        SqliteStyleProfileStore styleStore = new(database.ConnectionString);
        await PublishProfileAsync(database, styleStore, userId, "Owned");
        StyleProfileRevisionId invalidRevisionId = StyleProfileRevisionId.New();
        if (useForeignRevision)
        {
            StyleProfile foreignProfile = await PublishProfileAsync(database, styleStore, 456, "Foreign");
            invalidRevisionId = foreignProfile.RevisionId;
        }
        await using (SqliteConnection connection = new(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys = OFF;
                UPDATE user_style_profile_selections
                SET revision_id = $revisionId
                WHERE telegram_user_id = $userId;
                """;
            command.Parameters.AddWithValue("$revisionId", invalidRevisionId.ToString());
            command.Parameters.AddWithValue("$userId", userId);
            await command.ExecuteNonQueryAsync();
        }
        SqliteTelegramIntakeStore intakeStore = new(database.ConnectionString);
        await intakeStore.SetInstructionAsync(userId, userId, "Собери обзор", CancellationToken.None);
        IntakeReservationResult.Reserved reservation = Assert.IsType<IntakeReservationResult.Reserved>(
            await intakeStore.ReserveAsync(
                new IntakeReservation(userId, userId, 10, "source", 100, 1_000, "intake/source.tmp"),
                CancellationToken.None));
        ArtifactId sourceArtifact = await RegisterArtifactAsync(database, "invalid-style-source.bin");
        await intakeStore.AcceptAsync(
            new IntakeAcceptance(reservation.SessionId, 10, sourceArtifact, "source", 100, 10_000_000),
            CancellationToken.None);

        IntakeCompletionResult.Rejected rejected = Assert.IsType<IntakeCompletionResult.Rejected>(
            await intakeStore.CompleteAsync(new IntakeCompletion(userId, userId, 30), CancellationToken.None));

        Assert.Equal("intake.style_profile_invalid", rejected.Code);
    }

    [Fact]
    public async Task StartupRecoveryFailsPendingItemsAndReleasesReservations()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        await store.ReserveAsync(
            new IntakeReservation(123, 123, 10, "pending", 524_288_000, 524_288_000, "intake/pending.tmp"),
            CancellationToken.None);

        PendingRecoveryResult recovery = await new SqliteTelegramIntakeStore(database.ConnectionString)
            .RecoverPendingAsync(CancellationToken.None);
        IntakeReservationResult next = await store.ReserveAsync(
            new IntakeReservation(123, 123, 20, "next", 524_288_000, 524_288_000, "intake/next.tmp"),
            CancellationToken.None);

        Assert.Equal(["intake/pending.tmp"], recovery.TemporaryRelativePaths.ToArray());
        Assert.IsType<IntakeReservationResult.Reserved>(next);
        TelegramIntakeSession session = Assert.IsType<TelegramIntakeSession>(
            await store.GetOpenAsync(123, 123, CancellationToken.None));
        Assert.Equal(TelegramIntakeItemStatus.Failed, session.Items[0].Status);
        Assert.Equal(TelegramIntakeItemStatus.Pending, session.Items[1].Status);
    }

    [Fact]
    public async Task InstructionStyleAndDurationSurviveRestart()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);

        await store.SetInstructionAsync(123, 123, "Собери обзор", CancellationToken.None);
        await store.SetStyleAsync(123, 123, RequestedReelsStyle.Cinematic, CancellationToken.None);
        await store.SetDurationAsync(123, 123, 30, CancellationToken.None);

        TelegramIntakeSession session = Assert.IsType<TelegramIntakeSession>(
            await new SqliteTelegramIntakeStore(database.ConnectionString)
                .GetOpenAsync(123, 123, CancellationToken.None));
        Assert.Equal("Собери обзор", session.Instruction);
        Assert.Equal(RequestedReelsStyle.Cinematic, session.RequestedStyle);
        Assert.Equal(30, session.TargetDurationSeconds);
    }

    [Fact]
    public async Task DuplicateMessageAndFileUniqueIdDoNotConsumeAdditionalSlots()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore store = new(database.ConnectionString);
        IntakeReservationResult.Reserved first = Assert.IsType<IntakeReservationResult.Reserved>(
            await store.ReserveAsync(
                new IntakeReservation(123, 123, 10, "same-file", 100, 1_000, "intake/a.tmp"),
                CancellationToken.None));

        IntakeReservationResult sameMessage = await store.ReserveAsync(
            new IntakeReservation(123, 123, 10, "same-file", 100, 1_000, "intake/a.tmp"),
            CancellationToken.None);
        IntakeReservationResult sameFile = await store.ReserveAsync(
            new IntakeReservation(123, 123, 20, "same-file", 100, 1_000, "intake/b.tmp"),
            CancellationToken.None);

        Assert.IsType<IntakeReservationResult.Duplicate>(sameMessage);
        Assert.IsType<IntakeReservationResult.Duplicate>(sameFile);
        TelegramIntakeSession session = Assert.IsType<TelegramIntakeSession>(
            await store.GetOpenAsync(123, 123, CancellationToken.None));
        Assert.Single(session.Items);
        Assert.Equal(first.SessionId, session.SessionId);
    }

    [Fact]
    public async Task AcceptedItemsSurviveRestartInTelegramMessageOrder()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        SqliteTelegramIntakeStore firstStore = new(database.ConnectionString);
        IntakeReservationResult.Reserved later = Assert.IsType<IntakeReservationResult.Reserved>(
            await firstStore.ReserveAsync(
                new IntakeReservation(123, 123, 20, "file-b", 200, 1_000, "intake/b.tmp"),
                CancellationToken.None));
        IntakeReservationResult.Reserved earlier = Assert.IsType<IntakeReservationResult.Reserved>(
            await firstStore.ReserveAsync(
                new IntakeReservation(123, 123, 10, "file-a", 100, 1_000, "intake/a.tmp"),
                CancellationToken.None));
        ArtifactId firstArtifact = await RegisterArtifactAsync(database, "a.bin");
        ArtifactId secondArtifact = await RegisterArtifactAsync(database, "b.bin");

        await firstStore.AcceptAsync(
            new IntakeAcceptance(later.SessionId, 20, secondArtifact, "bbb", 200, 2_000_000),
            CancellationToken.None);
        await firstStore.AcceptAsync(
            new IntakeAcceptance(earlier.SessionId, 10, firstArtifact, "aaa", 100, 1_000_000),
            CancellationToken.None);

        TelegramIntakeSession? restored = await new SqliteTelegramIntakeStore(database.ConnectionString)
            .GetOpenAsync(123, 123, CancellationToken.None);

        Assert.NotNull(restored);
        Assert.Equal([10L, 20L], restored.Items.Select(item => item.MessageId).ToArray());
        Assert.All(restored.Items, item => Assert.Equal(TelegramIntakeItemStatus.Accepted, item.Status));
        Assert.Equal([firstArtifact, secondArtifact], restored.Items.Select(item => item.ArtifactId!.Value).ToArray());
    }

    private static async Task<ArtifactId> RegisterArtifactAsync(
        TemporarySqliteDatabase database,
        string fileName)
    {
        ArtifactId artifactId = ArtifactId.New();
        ArtifactRegistrationResult result = await new SqliteArtifactStore(database.ConnectionString)
            .RegisterAsync(
                new ArtifactRecord(
                    artifactId,
                    "OriginalVideo",
                    $"jobs/intake/{fileName}",
                    "hash",
                    1,
                    "{}",
                    null,
                    "test"),
                CancellationToken.None);
        Assert.IsType<ArtifactRegistrationResult.Created>(result);
        return artifactId;
    }

    private static async Task<StyleProfile> PublishProfileAsync(
        TemporarySqliteDatabase database,
        SqliteStyleProfileStore store,
        long userId,
        string name)
    {
        Guid sessionId = Guid.NewGuid();
        ArtifactId referenceArtifact = await RegisterStyleArtifactAsync(database, "style-reference");
        ArtifactId analysisArtifact = await RegisterStyleArtifactAsync(database, "style-analysis");
        StyleProfile profile = CreateProfile();
        await store.StartIntakeAsync(sessionId, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(sessionId, userId, name, CancellationToken.None);
        await store.AttachReferenceAsync(sessionId, userId, referenceArtifact, CancellationToken.None);
        Assert.IsType<PublishStyleProfileRevisionResult.Created>(await store.PublishAsync(
            sessionId, userId, profile, analysisArtifact, CancellationToken.None));
        return profile;
    }

    private static async Task<ArtifactId> RegisterStyleArtifactAsync(
        TemporarySqliteDatabase database,
        string type)
    {
        ArtifactId artifactId = ArtifactId.New();
        ArtifactRegistrationResult result = await new SqliteArtifactStore(database.ConnectionString)
            .RegisterAsync(
                new ArtifactRecord(
                    artifactId,
                    type,
                    $"style-profiles/{artifactId}",
                    new string('a', 64),
                    1,
                    null,
                    null,
                    "test"),
                CancellationToken.None);
        Assert.IsType<ArtifactRegistrationResult.Created>(result);
        return artifactId;
    }

    private static StyleProfile CreateProfile() => new(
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
            new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Unknown, 0m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
        new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
        new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m)),
        new AudioStyleProfile(StyleMetric.Unknown(), StyleMetric.Unknown()),
        [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))],
        EditingRecipe.Create(
            [new RecipeShot(0m, 0.5m), new RecipeShot(0.5m, 1m)],
            [new RecipeTransition(1, RecipeTransitionKind.Cut, 1)],
            new CaptionRecipe(
                0.1m, 0.7m, 0.8m, 0.2m, 0.04m, CaptionWeight.Bold,
                "#FFFFFF", "#000000", 0.7m, CaptionBorder.None,
                CaptionCasing.AsSpoken, CaptionAnimationKind.None, 2),
            new PaletteRecipe("#000000", "#FFFFFF", "#FF0000"),
            new HookRecipe(HookTreatment.ProductReveal, 30),
            [new RecipeEffect(RecipeEffectKind.None, 0m)],
            [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]));
}
