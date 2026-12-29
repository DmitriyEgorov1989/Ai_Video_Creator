using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Storage;

public sealed class SqliteStyleProfileStoreTests
{
    [Fact]
    public async Task ApprovalUseCaseChecksPreviewAndPublishesOnlyCaptionChangesWithoutAi()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "usecase-reference.mp4");
        ArtifactId originalArtifact = await RegisterArtifactAsync(database, "style-analysis", "usecase-base.json");
        ArtifactId approvedArtifact = await RegisterArtifactAsync(database, "style-analysis", "usecase-next.json");
        const long owner = 123456;
        IStyleProfileStore store = new SqliteStyleProfileStore(database.ConnectionString);
        StyleProfile basis = CreateV3Profile();
        Guid initial = Guid.NewGuid();
        await store.StartIntakeAsync(initial, owner, owner, CancellationToken.None);
        await store.SetIntakeNameAsync(initial, owner, "Use case template", CancellationToken.None);
        await store.AttachReferenceAsync(initial, owner, reference, CancellationToken.None);
        await store.PublishAsync(initial, owner, basis, originalArtifact, CancellationToken.None);
        CaptionAppearance appearance = new(CreateRecipe().Captions, CaptionFontPreset.PTSerif,
            CaptionHighlightKind.None, "#111111", 0m, 0m, true, italic: true,
            ownerApproval: new CaptionOwnerApproval(new string('a', 64), DateTimeOffset.Parse("2026-12-24T12:00:00Z")));
        ApprovalPublisher publisher = new(approvedArtifact);
        ApproveCaptionAppearanceUseCase useCase = new(store, publisher);
        Guid operation = Guid.NewGuid();
        Assert.IsType<PublishStyleProfileRevisionResult.Rejected>(await useCase.ExecuteAsync(
            operation, owner, basis.RevisionId, appearance, new string('b', 64), CancellationToken.None));
        Assert.Equal(0, publisher.CallCount);
        var result = Assert.IsType<PublishStyleProfileRevisionResult.Created>(await useCase.ExecuteAsync(
            operation, owner, basis.RevisionId, appearance, new string('a', 64), CancellationToken.None));
        Assert.Equal(appearance, result.Revision.Profile.CaptionAppearance);
        Assert.Equal(basis.Pacing, result.Revision.Profile.Pacing);
        Assert.Equal(basis.Provenance.ToArray(), result.Revision.Profile.Provenance.ToArray());
        Assert.Equal(0m, result.Revision.Profile.CaptionAppearance!.ConfidenceFraction);
        Assert.IsType<PublishStyleProfileRevisionResult.Existing>(await useCase.ExecuteAsync(
            operation, owner, basis.RevisionId, appearance, new string('a', 64), CancellationToken.None));
        Assert.Empty(await store.ListRecoverableIntakesAsync(CancellationToken.None));
    }

    private sealed class ApprovalPublisher(ArtifactId artifactId) : IStyleProfileArtifactPublisher
    {
        public int CallCount { get; private set; }
        public Task<StyleProfileArtifactPublicationResult> PublishAsync(Guid sessionId, long telegramUserId,
            StyleProfile profile, ArtifactId referenceArtifactId, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult<StyleProfileArtifactPublicationResult>(new StyleProfileArtifactPublicationResult.Published(artifactId));
        }
    }

    [Fact]
    public async Task OwnerApprovalPublishesAtomicallyAndRepeatPreservesSelectionAndBaseRevision()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "approved-reference.mp4");
        ArtifactId originalArtifact = await RegisterArtifactAsync(database, "style-analysis", "approved-base.json");
        ArtifactId approvedArtifact = await RegisterArtifactAsync(database, "style-analysis", "approved-next.json");
        const long owner = 123456;
        IStyleProfileStore store = new SqliteStyleProfileStore(database.ConnectionString);
        StyleProfile basis = CreateV3Profile();
        Guid initial = Guid.NewGuid();
        await store.StartIntakeAsync(initial, owner, owner, CancellationToken.None);
        await store.SetIntakeNameAsync(initial, owner, "Approved template", CancellationToken.None);
        await store.AttachReferenceAsync(initial, owner, reference, CancellationToken.None);
        await store.PublishAsync(initial, owner, basis, originalArtifact, CancellationToken.None);
        CaptionAppearance appearance = new(CreateRecipe().Captions, CaptionFontPreset.PTSerif,
            CaptionHighlightKind.None, "#111111", 0m, 0m, true, italic: true,
            ownerApproval: new CaptionOwnerApproval(new string('a', 64), DateTimeOffset.Parse("2026-12-24T12:00:00Z")));
        StyleProfile approved = new(basis, StyleProfileRevisionId.New(), appearance);
        Guid operation = Guid.NewGuid();

        Assert.IsType<PublishStyleProfileRevisionResult.Rejected>(await store.PublishOwnerApprovedAsync(
            operation, owner, basis.RevisionId, approved, ArtifactId.New(), CancellationToken.None));
        Assert.Empty(await store.ListRecoverableIntakesAsync(CancellationToken.None));
        Assert.IsType<PublishStyleProfileRevisionResult.Created>(await store.PublishOwnerApprovedAsync(
            operation, owner, basis.RevisionId, approved, approvedArtifact, CancellationToken.None));
        store = new SqliteStyleProfileStore(database.ConnectionString);
        Assert.Equal(approved.RevisionId, (await store.GetActiveAsync(owner, CancellationToken.None))!.RevisionId);
        Assert.Equal(appearance, (await store.GetRevisionAsync(owner, approved.RevisionId, CancellationToken.None))!.Profile.CaptionAppearance);
        Assert.Equal(basis.Fingerprint, (await store.GetRevisionAsync(owner, basis.RevisionId, CancellationToken.None))!.Profile.Fingerprint);
        Assert.Empty(await store.ListRecoverableIntakesAsync(CancellationToken.None));
        await store.SetActiveAsync(owner, basis.RevisionId, CancellationToken.None);
        Assert.IsType<PublishStyleProfileRevisionResult.Existing>(await store.PublishOwnerApprovedAsync(
            operation, owner, basis.RevisionId, approved, approvedArtifact, CancellationToken.None));
        Assert.Equal(basis.RevisionId, (await store.GetActiveAsync(owner, CancellationToken.None))!.RevisionId);
        Assert.IsType<PublishStyleProfileRevisionResult.Rejected>(await store.PublishOwnerApprovedAsync(
            Guid.NewGuid(), owner + 1, basis.RevisionId, approved, approvedArtifact, CancellationToken.None));
    }

    [Fact]
    public async Task RevisionIntakePublishesV4WithoutOverwritingOldProfileOrRepeatingSession()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "revision-reference.mp4");
        ArtifactId firstArtifact = await RegisterArtifactAsync(database, "style-analysis", "revision-v3.json");
        ArtifactId nextArtifact = await RegisterArtifactAsync(database, "style-analysis", "revision-v4.json");
        StyleProfile old = CreateV3Profile();
        const long owner = 123456;
        IStyleProfileStore store = new SqliteStyleProfileStore(database.ConnectionString);
        Guid firstSession = Guid.NewGuid();
        await store.StartIntakeAsync(firstSession, owner, owner, CancellationToken.None);
        await store.SetIntakeNameAsync(firstSession, owner, "Existing template", CancellationToken.None);
        await store.AttachReferenceAsync(firstSession, owner, reference, CancellationToken.None);
        await store.PublishAsync(firstSession, owner, old, firstArtifact, CancellationToken.None);
        Guid revisionSession = Guid.NewGuid();

        var started = Assert.IsType<StartStyleProfileIntakeResult.Started>(await store.StartRevisionIntakeAsync(
            revisionSession, owner, owner, old.RevisionId, CancellationToken.None));

        Assert.Equal(StyleProfileIntakeStatus.Analyzing, started.Session.Status);
        Assert.Equal(old.RevisionId, started.Session.BaseRevisionId);
        Assert.Equal(reference, started.Session.ReferenceArtifactId);
        Assert.IsType<StartStyleProfileIntakeResult.Existing>(await store.StartRevisionIntakeAsync(
            revisionSession, owner, owner, old.RevisionId, CancellationToken.None));
        StyleProfile next = new(old, StyleProfileRevisionId.New(), new CaptionAppearance(CreateRecipe().Captions,
            CaptionFontPreset.Montserrat, CaptionHighlightKind.None, "#FFFF00", 0m, 0.9m, true));
        Assert.IsType<PublishStyleProfileRevisionResult.Created>(await store.PublishAsync(revisionSession, owner, next, nextArtifact, CancellationToken.None));
        Assert.Single(await store.ListProfilesAsync(owner, CancellationToken.None));
        Assert.Equal(old.Fingerprint, (await store.GetRevisionAsync(owner, old.RevisionId, CancellationToken.None))!.Profile.Fingerprint);
        Assert.Equal(next.Fingerprint, (await store.GetRevisionAsync(owner, next.RevisionId, CancellationToken.None))!.Profile.Fingerprint);
        Assert.Equal(next.RevisionId, (await store.GetActiveAsync(owner, CancellationToken.None))!.RevisionId);
        Assert.IsType<StartStyleProfileIntakeResult.Rejected>(await store.StartRevisionIntakeAsync(Guid.NewGuid(), owner + 1, owner + 1, old.RevisionId, CancellationToken.None));
    }

    private static StyleProfile CreateV3Profile()
    {
        StyleProfile legacy = CreateProfile();
        return new StyleProfile(legacy.Id, legacy.RevisionId, legacy.Pacing, legacy.Speech, legacy.Visual,
            new CaptionStyleProfile(new(CaptionLayout.Unknown, 0m)), new TransitionStyleProfile(new(TransitionKind.Cut, 1m)),
            legacy.Audio, legacy.Provenance, new ReferenceStyleAnalysis(new ReferenceMediaMetadata(3_000, 360, 640, new(30, 1)),
                [new ReferenceStyleShot(0m, 1m, ReferenceMotionCategory.Static)], StyleMetric.Unknown(),
                new ReferenceCaptionAvailability(ReferenceCaptionAvailabilityStatus.Unavailable, ReferenceCaptionUnavailableReason.WindowsOcrUnavailable)));
    }

    [Fact]
    public async Task V4AppearanceSurvivesRepeatedMigrationAndStoreRestart()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "v4-reference.mp4");
        ArtifactId analysis = await RegisterArtifactAsync(database, "style-analysis", "v4-analysis.json");
        StyleProfile legacy = CreateProfile();
        ReferenceStyleAnalysis measurements = new(new ReferenceMediaMetadata(3_000, 360, 640, new(30, 1)),
            [new ReferenceStyleShot(0m, 1m, ReferenceMotionCategory.Static)], StyleMetric.Unknown(),
            new ReferenceCaptionAvailability(ReferenceCaptionAvailabilityStatus.Unavailable, ReferenceCaptionUnavailableReason.WindowsOcrUnavailable));
        StyleProfile v3 = new(legacy.Id, legacy.RevisionId, legacy.Pacing, legacy.Speech, legacy.Visual,
            new CaptionStyleProfile(new(CaptionLayout.Unknown, 0m)), new TransitionStyleProfile(new(TransitionKind.Cut, 1m)),
            legacy.Audio, legacy.Provenance, measurements);
        CaptionAppearance appearance = new(CreateRecipe().Captions, CaptionFontPreset.Montserrat, CaptionHighlightKind.ActiveWord, "#FFFF00", 0.001m, 0.9m, true);
        StyleProfile v4 = new(v3, StyleProfileRevisionId.New(), appearance);
        const long owner = 123456;
        Guid session = Guid.NewGuid();
        SqliteStyleProfileStore store = new(database.ConnectionString);
        await store.StartIntakeAsync(session, owner, owner, CancellationToken.None);
        await store.SetIntakeNameAsync(session, owner, "V4", CancellationToken.None);
        await store.AttachReferenceAsync(session, owner, reference, CancellationToken.None);

        Assert.IsType<PublishStyleProfileRevisionResult.Created>(await store.PublishAsync(session, owner, v4, analysis, CancellationToken.None));
        await new SqliteMigrationRunner(database.ConnectionString).InitializeAsync(CancellationToken.None);
        var restored = await new SqliteStyleProfileStore(database.ConnectionString).GetRevisionAsync(owner, v4.RevisionId, CancellationToken.None);

        Assert.Equal(4, restored?.Profile.SchemaVersion);
        Assert.Equal(appearance, restored?.Profile.CaptionAppearance);
        Assert.Equal(v4.Fingerprint, restored?.Profile.Fingerprint);
    }

    [Fact]
    public async Task PublishedRevisionAndActiveSelectionSurviveNewStoreInstance()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId referenceArtifactId = await RegisterArtifactAsync(database, "style-reference", "reference.mp4");
        ArtifactId analysisArtifactId = await RegisterArtifactAsync(database, "style-analysis", "analysis.json");
        Guid sessionId = Guid.NewGuid();
        const long userId = 123456789;
        StyleProfile profile = CreateProfile();
        SqliteStyleProfileStore store = new(database.ConnectionString);

        Assert.IsType<StartStyleProfileIntakeResult.Started>(
            await store.StartIntakeAsync(sessionId, userId, userId, CancellationToken.None));
        Assert.IsType<StyleProfileIntakeUpdateResult.Updated>(
            await store.SetIntakeNameAsync(sessionId, userId, "Мой стиль", CancellationToken.None));
        Assert.IsType<StyleProfileIntakeUpdateResult.Updated>(
            await store.AttachReferenceAsync(sessionId, userId, referenceArtifactId, CancellationToken.None));
        Assert.IsType<PublishStyleProfileRevisionResult.Created>(
            await store.PublishAsync(sessionId, userId, profile, analysisArtifactId, CancellationToken.None));

        SqliteStyleProfileStore restartedStore = new(database.ConnectionString);
        StoredStyleProfileRevision? restored = await restartedStore.GetRevisionAsync(
            userId,
            profile.RevisionId,
            CancellationToken.None);
        ActiveStyleProfileSelection? selection = await restartedStore.GetActiveAsync(
            userId,
            CancellationToken.None);
        StoredStyleProfile namedProfile = Assert.Single(await restartedStore.ListProfilesAsync(
            userId,
            CancellationToken.None));
        StyleProfileLibraryItem libraryItem = Assert.Single(await restartedStore.ListLibraryAsync(
            userId,
            CancellationToken.None));

        Assert.NotNull(restored);
        Assert.Equal(profile.Id, namedProfile.Id);
        Assert.Equal("Мой стиль", namedProfile.Name);
        Assert.Equal("МОЙ СТИЛЬ", namedProfile.NormalizedName);
        Assert.Equal(profile.Id, restored.Profile.Id);
        Assert.Equal(profile.RevisionId, restored.Profile.RevisionId);
        Assert.Equal(profile.Fingerprint, restored.Profile.Fingerprint);
        Assert.Equal(referenceArtifactId, restored.ReferenceArtifactId);
        Assert.Equal(analysisArtifactId, restored.AnalysisArtifactId);
        Assert.Equal(profile.Id, selection?.ProfileId);
        Assert.Equal(profile.RevisionId, selection?.RevisionId);
        Assert.Equal(profile.Id, libraryItem.ProfileId);
        Assert.Equal(profile.RevisionId, libraryItem.RevisionId);
        Assert.Equal("Мой стиль", libraryItem.Name);
    }

    [Fact]
    public async Task V2RevisionAndRecipeHashSurviveNewStoreInstance()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "v2-reference.mp4");
        ArtifactId analysis = await RegisterArtifactAsync(database, "style-analysis", "v2-analysis.json");
        const long userId = 987654321;
        Guid sessionId = Guid.NewGuid();
        StyleProfile profile = CreateProfile(CreateRecipe());
        SqliteStyleProfileStore store = new(database.ConnectionString);
        await store.StartIntakeAsync(sessionId, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(sessionId, userId, "V2", CancellationToken.None);
        await store.AttachReferenceAsync(sessionId, userId, reference, CancellationToken.None);

        Assert.IsType<PublishStyleProfileRevisionResult.Created>(
            await store.PublishAsync(sessionId, userId, profile, analysis, CancellationToken.None));
        StoredStyleProfileRevision? restored = await new SqliteStyleProfileStore(database.ConnectionString)
            .GetRevisionAsync(userId, profile.RevisionId, CancellationToken.None);

        Assert.Equal(2, restored?.Profile.SchemaVersion);
        Assert.Equal(profile.EditingRecipe?.RecipeHash, restored?.Profile.EditingRecipe?.RecipeHash);
        Assert.Equal(profile.Fingerprint, restored?.Profile.Fingerprint);
    }

    [Fact]
    public async Task V3ReferenceAnalysisSurvivesNewStoreInstance()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "v3-reference.mp4");
        ArtifactId analysis = await RegisterArtifactAsync(database, "style-analysis", "v3-analysis.json");
        const long userId = 987654322;
        Guid sessionId = Guid.NewGuid();
        StyleProfile legacy = CreateProfile();
        ReferenceStyleAnalysis referenceAnalysis = new(
            new ReferenceMediaMetadata(6_000, 360, 640, new(30, 1)),
            [
                new ReferenceStyleShot(0m, 0.5m, ReferenceMotionCategory.Pan),
                new ReferenceStyleShot(0.5m, 1m, ReferenceMotionCategory.Static)
            ],
            StyleMetric.Known(120m, 1m),
            new ReferenceCaptionAvailability(
                ReferenceCaptionAvailabilityStatus.Unavailable,
                ReferenceCaptionUnavailableReason.WindowsOcrUnavailable));
        StyleProfile profile = new(
            legacy.Id,
            legacy.RevisionId,
            legacy.Pacing,
            legacy.Speech,
            legacy.Visual,
            legacy.Captions,
            new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Cut, 1m)),
            legacy.Audio,
            legacy.Provenance,
            referenceAnalysis);
        SqliteStyleProfileStore store = new(database.ConnectionString);
        await store.StartIntakeAsync(sessionId, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(sessionId, userId, "V3", CancellationToken.None);
        await store.AttachReferenceAsync(sessionId, userId, reference, CancellationToken.None);

        Assert.IsType<PublishStyleProfileRevisionResult.Created>(
            await store.PublishAsync(sessionId, userId, profile, analysis, CancellationToken.None));
        StoredStyleProfileRevision? restored = await new SqliteStyleProfileStore(database.ConnectionString)
            .GetRevisionAsync(userId, profile.RevisionId, CancellationToken.None);

        Assert.Equal(3, restored?.Profile.SchemaVersion);
        Assert.Equal(120m, restored?.Profile.ReferenceAnalysis?.BeatsPerMinute.Value);
        Assert.Equal(profile.Fingerprint, restored?.Profile.Fingerprint);
    }

    [Fact]
    public async Task DuplicateNormalizedNameReturnsExpectedConflict()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId referenceArtifactId = await RegisterArtifactAsync(database, "style-reference", "first-reference.mp4");
        ArtifactId analysisArtifactId = await RegisterArtifactAsync(database, "style-analysis", "first-analysis.json");
        const long userId = 123456789;
        SqliteStyleProfileStore store = new(database.ConnectionString);
        Guid firstSessionId = Guid.NewGuid();
        StyleProfile firstProfile = CreateProfile();
        await store.StartIntakeAsync(firstSessionId, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(firstSessionId, userId, "Мой стиль", CancellationToken.None);
        await store.AttachReferenceAsync(firstSessionId, userId, referenceArtifactId, CancellationToken.None);
        await store.PublishAsync(firstSessionId, userId, firstProfile, analysisArtifactId, CancellationToken.None);

        Guid duplicateSessionId = Guid.NewGuid();
        await store.StartIntakeAsync(duplicateSessionId, userId, userId, CancellationToken.None);
        StyleProfileIntakeUpdateResult result = await store.SetIntakeNameAsync(
            duplicateSessionId,
            userId,
            "  мой   СТИЛЬ  ",
            CancellationToken.None);

        StyleProfileIntakeUpdateResult.DuplicateName conflict =
            Assert.IsType<StyleProfileIntakeUpdateResult.DuplicateName>(result);
        Assert.Equal(firstProfile.Id, conflict.ExistingProfileId);
    }

    [Fact]
    public async Task SameDeterministicRevisionCompletesSecondIntakeWithoutDuplicate()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId reference = await RegisterArtifactAsync(database, "style-reference", "same-reference.mp4");
        ArtifactId analysis = await RegisterArtifactAsync(database, "style-analysis", "same-analysis.json");
        const long userId = 123456789;
        SqliteStyleProfileStore store = new(database.ConnectionString);
        StyleProfile profile = CreateProfile();

        Guid firstSession = Guid.NewGuid();
        await store.StartIntakeAsync(firstSession, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(firstSession, userId, "First", CancellationToken.None);
        await store.AttachReferenceAsync(firstSession, userId, reference, CancellationToken.None);
        await store.PublishAsync(firstSession, userId, profile, analysis, CancellationToken.None);

        Guid secondSession = Guid.NewGuid();
        await store.StartIntakeAsync(secondSession, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(secondSession, userId, "Second", CancellationToken.None);
        await store.AttachReferenceAsync(secondSession, userId, reference, CancellationToken.None);
        PublishStyleProfileRevisionResult repeated = await store.PublishAsync(
            secondSession, userId, profile, analysis, CancellationToken.None);

        PublishStyleProfileRevisionResult.Existing existing =
            Assert.IsType<PublishStyleProfileRevisionResult.Existing>(repeated);
        Assert.Equal(profile.RevisionId, existing.Selection.RevisionId);
        Assert.Single(await store.ListProfilesAsync(userId, CancellationToken.None));
        Assert.Single(await store.ListLibraryAsync(userId, CancellationToken.None));
        Assert.Null(await store.GetOpenIntakeAsync(userId, CancellationToken.None));
    }

    [Fact]
    public async Task UnfinishedIntakeStatesSurviveNewStoreInstance()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId referenceArtifactId = await RegisterArtifactAsync(database, "style-reference", "pending-reference.mp4");
        SqliteStyleProfileStore store = new(database.ConnectionString);
        Guid awaitingNameId = Guid.NewGuid();
        Guid awaitingReferenceId = Guid.NewGuid();
        Guid analyzingId = Guid.NewGuid();
        await store.StartIntakeAsync(awaitingNameId, 101, 101, CancellationToken.None);
        await store.StartIntakeAsync(awaitingReferenceId, 102, 102, CancellationToken.None);
        await store.SetIntakeNameAsync(awaitingReferenceId, 102, "Reference pending", CancellationToken.None);
        await store.StartIntakeAsync(analyzingId, 103, 103, CancellationToken.None);
        await store.SetIntakeNameAsync(analyzingId, 103, "Analysis pending", CancellationToken.None);
        await store.AttachReferenceAsync(analyzingId, 103, referenceArtifactId, CancellationToken.None);

        IReadOnlyList<StyleProfileIntakeSession> restored =
            await new SqliteStyleProfileStore(database.ConnectionString)
                .ListRecoverableIntakesAsync(CancellationToken.None);

        Assert.Equal(3, restored.Count);
        Assert.Contains(restored, session =>
            session.SessionId == awaitingNameId && session.Status == StyleProfileIntakeStatus.AwaitingName);
        Assert.Contains(restored, session =>
            session.SessionId == awaitingReferenceId && session.Status == StyleProfileIntakeStatus.AwaitingReferenceVideo);
        Assert.Contains(restored, session =>
            session.SessionId == analyzingId
            && session.Status == StyleProfileIntakeStatus.Analyzing
            && session.ReferenceArtifactId == referenceArtifactId);
    }

    [Fact]
    public async Task PublishedRevisionCannotBeUpdated()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId referenceArtifactId = await RegisterArtifactAsync(database, "style-reference", "immutable-reference.mp4");
        ArtifactId analysisArtifactId = await RegisterArtifactAsync(database, "style-analysis", "immutable-analysis.json");
        SqliteStyleProfileStore store = new(database.ConnectionString);
        Guid sessionId = Guid.NewGuid();
        StyleProfile profile = CreateProfile();
        await store.StartIntakeAsync(sessionId, 123, 123, CancellationToken.None);
        await store.SetIntakeNameAsync(sessionId, 123, "Immutable", CancellationToken.None);
        await store.AttachReferenceAsync(sessionId, 123, referenceArtifactId, CancellationToken.None);
        await store.PublishAsync(sessionId, 123, profile, analysisArtifactId, CancellationToken.None);

        await using SqliteConnection connection = new(database.ConnectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "UPDATE style_profile_revisions SET fingerprint = $value WHERE revision_id = $revisionId;";
        command.Parameters.AddWithValue("$value", new string('b', 64));
        command.Parameters.AddWithValue("$revisionId", profile.RevisionId.ToString());

        SqliteException exception = await Assert.ThrowsAsync<SqliteException>(
            () => command.ExecuteNonQueryAsync());
        Assert.Contains("immutable", exception.Message, StringComparison.OrdinalIgnoreCase);
        StoredStyleProfileRevision? restored = await store.GetRevisionAsync(
            123, profile.RevisionId, CancellationToken.None);
        Assert.Equal(profile.Fingerprint, restored?.Profile.Fingerprint);
    }

    [Fact]
    public async Task FailedNewAnalysisDoesNotChangePreviousActiveSelection()
    {
        await using TemporarySqliteDatabase database = await TemporarySqliteDatabase.CreateAsync();
        ArtifactId firstReference = await RegisterArtifactAsync(database, "style-reference", "active-reference.mp4");
        ArtifactId firstAnalysis = await RegisterArtifactAsync(database, "style-analysis", "active-analysis.json");
        ArtifactId secondReference = await RegisterArtifactAsync(database, "style-reference", "failed-reference.mp4");
        SqliteStyleProfileStore store = new(database.ConnectionString);
        const long userId = 123;
        Guid firstSessionId = Guid.NewGuid();
        StyleProfile firstProfile = CreateProfile();
        await store.StartIntakeAsync(firstSessionId, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(firstSessionId, userId, "Active", CancellationToken.None);
        await store.AttachReferenceAsync(firstSessionId, userId, firstReference, CancellationToken.None);
        await store.PublishAsync(firstSessionId, userId, firstProfile, firstAnalysis, CancellationToken.None);
        Guid failedSessionId = Guid.NewGuid();
        await store.StartIntakeAsync(failedSessionId, userId, userId, CancellationToken.None);
        await store.SetIntakeNameAsync(failedSessionId, userId, "Failed", CancellationToken.None);
        await store.AttachReferenceAsync(failedSessionId, userId, secondReference, CancellationToken.None);

        Assert.IsType<StyleProfileIntakeUpdateResult.Updated>(await store.FailIntakeAsync(
            failedSessionId,
            userId,
            "style_profile.analysis_failed",
            "Analysis failed.",
            CancellationToken.None));

        ActiveStyleProfileSelection? selection = await new SqliteStyleProfileStore(database.ConnectionString)
            .GetActiveAsync(userId, CancellationToken.None);
        Assert.Equal(firstProfile.Id, selection?.ProfileId);
        Assert.Equal(firstProfile.RevisionId, selection?.RevisionId);
    }

    private static async Task<ArtifactId> RegisterArtifactAsync(
        TemporarySqliteDatabase database,
        string type,
        string fileName)
    {
        ArtifactId artifactId = ArtifactId.New();
        ArtifactRegistrationResult result = await new SqliteArtifactStore(database.ConnectionString).RegisterAsync(
            new ArtifactRecord(
                artifactId,
                type,
                $"style-profiles/{fileName}",
                new string('a', 64),
                1,
                null,
                null,
                "test"),
            CancellationToken.None);
        Assert.IsType<ArtifactRegistrationResult.Created>(result);
        return artifactId;
    }

    private static StyleProfile CreateProfile(EditingRecipe? recipe = null)
    {
        StyleProfileId id = StyleProfileId.New();
        StyleProfileRevisionId revisionId = StyleProfileRevisionId.New();
        PacingStyleProfile pacing = new(
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown(),
            StyleMetric.Unknown());
        SpeechStyleProfile speech = new(StyleMetric.Unknown(), StyleMetric.Unknown(), StyleMetric.Unknown());
        VisualStyleProfile visual = new(
            new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m),
            new StyleCategory<ExposureStyle>(ExposureStyle.Unknown, 0m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Unknown, 0m),
            new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m));
        CaptionStyleProfile captions = new(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m));
        TransitionStyleProfile transitions = new(new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m));
        AudioStyleProfile audio = new(StyleMetric.Unknown(), StyleMetric.Unknown());
        StyleProfileProvenance[] provenance =
            [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))];
        return recipe is null
            ? new StyleProfile(id, revisionId, pacing, speech, visual, captions, transitions, audio, provenance)
            : new StyleProfile(id, revisionId, pacing, speech, visual, captions, transitions, audio, provenance, recipe);
    }

    private static EditingRecipe CreateRecipe() => EditingRecipe.Create(
        [new RecipeShot(0m, 0.5m), new RecipeShot(0.5m, 1m)],
        [new RecipeTransition(1, RecipeTransitionKind.Cut, 1)],
        new CaptionRecipe(
            0.1m, 0.7m, 0.8m, 0.2m, 0.04m, CaptionWeight.Bold,
            "#FFFFFF", "#000000", 0.7m, CaptionBorder.None,
            CaptionCasing.AsSpoken, CaptionAnimationKind.None, 2),
        new PaletteRecipe("#000000", "#FFFFFF", "#FF0000"),
        new HookRecipe(HookTreatment.ProductReveal, 30),
        [new RecipeEffect(RecipeEffectKind.None, 0m)],
        [new StyleProfileProvenance("test", "1.0.0", new string('a', 64))]);
}
