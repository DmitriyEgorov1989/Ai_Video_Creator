using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Validation;

namespace VideoFactory.VideoProduction.Infrastructure.Storage;

/// <summary>Сохраняет пользовательские профили монтажа и их intake-сессии в SQLite.</summary>
public sealed class SqliteStyleProfileStore : IStyleProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly string connectionString;

    /// <summary>Создаёт SQLite store профилей.</summary>
    /// <param name="connectionString">Непустая строка подключения.</param>
    public SqliteStyleProfileStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));

        this.connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT profile_id, telegram_user_id, display_name, normalized_name, created_at
            FROM style_profiles
            WHERE telegram_user_id = $userId
            ORDER BY created_at, profile_id;
            """;
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<StoredStyleProfile> profiles = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            profiles.Add(new StoredStyleProfile(
                new StyleProfileId(Guid.ParseExact(reader.GetString(0), "N")),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
        }
        return profiles;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.profile_id, r.revision_id, p.display_name
            FROM style_profiles p
            JOIN style_profile_revisions r ON r.profile_id = p.profile_id
            WHERE p.telegram_user_id = $userId
              AND r.revision_id = (
                  SELECT latest.revision_id
                  FROM style_profile_revisions latest
                  WHERE latest.profile_id = p.profile_id
                  ORDER BY latest.created_at DESC, latest.revision_id DESC
                  LIMIT 1)
            ORDER BY p.created_at, p.profile_id;
            """;
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<StyleProfileLibraryItem> items = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new StyleProfileLibraryItem(
                new StyleProfileId(Guid.ParseExact(reader.GetString(0), "N")),
                new StyleProfileRevisionId(Guid.ParseExact(reader.GetString(1), "N")),
                reader.GetString(2)));
        }
        return items;
    }

    /// <inheritdoc />
    public async Task<StartStyleProfileIntakeResult> StartRevisionIntakeAsync(Guid sessionId, long telegramUserId,
        long telegramChatId, StyleProfileRevisionId baseRevisionId, CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty || telegramUserId <= 0 || telegramChatId == 0 || baseRevisionId.IsEmpty)
            return new StartStyleProfileIntakeResult.Rejected("style_profile.revision_invalid", "Revision intake identifiers are invalid.");
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await GetIntakeAsync(connection, transaction, sessionId, telegramUserId, cancellationToken);
        if (existing is not null)
            return existing.BaseRevisionId == baseRevisionId ? new StartStyleProfileIntakeResult.Existing(existing)
                : new StartStyleProfileIntakeResult.Conflict(existing);
        var open = await GetOpenIntakeAsync(connection, transaction, telegramUserId, cancellationToken);
        if (open is not null) return new StartStyleProfileIntakeResult.Conflict(open);
        var basis = await GetRevisionAsync(connection, transaction, telegramUserId, baseRevisionId, cancellationToken);
        if (basis?.Profile.ReferenceAnalysis is null)
            return new StartStyleProfileIntakeResult.Rejected("style_profile.revision_not_found", "An owned V3/V4 base revision is required.");
        var profile = await GetProfileAsync(connection, transaction, telegramUserId, basis.Profile.Id, cancellationToken);
        if (profile is null) return new StartStyleProfileIntakeResult.Rejected("style_profile.revision_not_found", "The owned profile was not found.");
        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO style_profile_intake_sessions
              (session_id, telegram_user_id, telegram_chat_id, status, display_name, normalized_name,
               reference_artifact_id, base_revision_id, created_at, updated_at)
            VALUES ($session, $owner, $chat, 2, $name, $normalized, $reference, $base, $now, $now);
            """;
        insert.Parameters.AddWithValue("$session", sessionId.ToString("N"));
        insert.Parameters.AddWithValue("$owner", telegramUserId);
        insert.Parameters.AddWithValue("$chat", telegramChatId);
        insert.Parameters.AddWithValue("$name", profile.Name);
        insert.Parameters.AddWithValue("$normalized", profile.NormalizedName);
        insert.Parameters.AddWithValue("$reference", basis.ReferenceArtifactId.ToString());
        insert.Parameters.AddWithValue("$base", baseRevisionId.ToString());
        insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        var created = (await GetIntakeAsync(connection, transaction, sessionId, telegramUserId, cancellationToken))!;
        await transaction.CommitAsync(cancellationToken);
        return new StartStyleProfileIntakeResult.Started(created);
    }

    /// <inheritdoc />
    public async Task<StartStyleProfileIntakeResult> StartIntakeAsync(
        Guid sessionId,
        long telegramUserId,
        long telegramChatId,
        CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty || telegramUserId <= 0 || telegramChatId == 0)
            return new StartStyleProfileIntakeResult.Rejected(
                "style_profile.intake_invalid",
                "Session and user identifiers must be positive, and chat ID must be non-zero.");

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO style_profile_intake_sessions (
                session_id, telegram_user_id, telegram_chat_id, status, created_at, updated_at)
            VALUES ($sessionId, $userId, $chatId, $status, $now, $now);
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$chatId", telegramChatId);
        command.Parameters.AddWithValue("$status", (int)StyleProfileIntakeStatus.AwaitingName);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        bool inserted = await command.ExecuteNonQueryAsync(cancellationToken) == 1;

        StyleProfileIntakeSession? byId = await GetIntakeAsync(
            connection, transaction: null, sessionId, telegramUserId, cancellationToken);
        if (inserted && byId is not null)
            return new StartStyleProfileIntakeResult.Started(byId);
        if (byId is not null)
            return new StartStyleProfileIntakeResult.Existing(byId);

        StyleProfileIntakeSession? current = await GetOpenIntakeAsync(
            connection, transaction: null, telegramUserId, cancellationToken);
        return current is not null
            ? new StartStyleProfileIntakeResult.Conflict(current)
            : new StartStyleProfileIntakeResult.Rejected(
                "style_profile.intake_not_created",
                "The style profile intake could not be created.");
    }

    /// <inheritdoc />
    public async Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(
        Guid sessionId,
        long telegramUserId,
        string name,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeName(name, out string displayName, out string normalizedName))
            return new StyleProfileIntakeUpdateResult.Rejected(
                "style_profile.name_invalid",
                "Style profile name must contain from 1 to 64 characters.");

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        StyleProfileIntakeSession? current = await GetIntakeAsync(
            connection, transaction: null, sessionId, telegramUserId, cancellationToken);
        if (current is null)
            return new StyleProfileIntakeUpdateResult.NotFound();
        if (current.Status == StyleProfileIntakeStatus.AwaitingReferenceVideo
            && string.Equals(current.NormalizedName, normalizedName, StringComparison.Ordinal))
            return new StyleProfileIntakeUpdateResult.AlreadyApplied(current);
        if (current.Status != StyleProfileIntakeStatus.AwaitingName)
            return new StyleProfileIntakeUpdateResult.Conflict(current);

        StyleProfileId? duplicate = await FindProfileByNameAsync(
            connection, transaction: null, telegramUserId, normalizedName, cancellationToken);
        if (duplicate is not null)
            return new StyleProfileIntakeUpdateResult.DuplicateName(duplicate.Value);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE style_profile_intake_sessions
            SET display_name = $displayName, normalized_name = $normalizedName,
                status = $nextStatus, updated_at = $updatedAt
            WHERE session_id = $sessionId AND telegram_user_id = $userId AND status = $currentStatus;
            """;
        command.Parameters.AddWithValue("$displayName", displayName);
        command.Parameters.AddWithValue("$normalizedName", normalizedName);
        command.Parameters.AddWithValue("$nextStatus", (int)StyleProfileIntakeStatus.AwaitingReferenceVideo);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$currentStatus", (int)StyleProfileIntakeStatus.AwaitingName);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        StyleProfileIntakeSession actual =
            (await GetIntakeAsync(connection, null, sessionId, telegramUserId, cancellationToken))!;
        return changed == 1
            ? new StyleProfileIntakeUpdateResult.Updated(actual)
            : new StyleProfileIntakeUpdateResult.Conflict(actual);
    }

    /// <inheritdoc />
    public async Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(
        Guid sessionId,
        long telegramUserId,
        ArtifactId referenceArtifactId,
        CancellationToken cancellationToken)
    {
        if (referenceArtifactId.IsEmpty)
            return new StyleProfileIntakeUpdateResult.Rejected(
                "style_profile.reference_invalid", "Reference artifact ID cannot be empty.");

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        StyleProfileIntakeSession? current = await GetIntakeAsync(
            connection, null, sessionId, telegramUserId, cancellationToken);
        if (current is null)
            return new StyleProfileIntakeUpdateResult.NotFound();
        if (current.Status == StyleProfileIntakeStatus.Analyzing
            && current.ReferenceArtifactId == referenceArtifactId)
            return new StyleProfileIntakeUpdateResult.AlreadyApplied(current);
        if (current.Status != StyleProfileIntakeStatus.AwaitingReferenceVideo)
            return new StyleProfileIntakeUpdateResult.Conflict(current);
        if (!await ArtifactExistsAsync(connection, null, referenceArtifactId, cancellationToken))
            return new StyleProfileIntakeUpdateResult.Rejected(
                "style_profile.reference_not_found", "Reference artifact was not found.");

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE style_profile_intake_sessions
            SET reference_artifact_id = $artifactId, status = $nextStatus, updated_at = $updatedAt
            WHERE session_id = $sessionId AND telegram_user_id = $userId AND status = $currentStatus;
            """;
        command.Parameters.AddWithValue("$artifactId", referenceArtifactId.ToString());
        command.Parameters.AddWithValue("$nextStatus", (int)StyleProfileIntakeStatus.Analyzing);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$currentStatus", (int)StyleProfileIntakeStatus.AwaitingReferenceVideo);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        StyleProfileIntakeSession actual =
            (await GetIntakeAsync(connection, null, sessionId, telegramUserId, cancellationToken))!;
        return changed == 1
            ? new StyleProfileIntakeUpdateResult.Updated(actual)
            : new StyleProfileIntakeUpdateResult.Conflict(actual);
    }

    /// <inheritdoc />
    public Task<PublishStyleProfileRevisionResult> PublishAsync(
        Guid sessionId,
        long telegramUserId,
        StyleProfile profile,
        ArtifactId analysisArtifactId,
        CancellationToken cancellationToken) =>
        PublishCoreAsync(sessionId, telegramUserId, profile, analysisArtifactId, null, cancellationToken);

    /// <inheritdoc />
    public Task<PublishStyleProfileRevisionResult> PublishOwnerApprovedAsync(Guid sessionId, long telegramUserId,
        StyleProfileRevisionId baseRevisionId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) =>
        PublishCoreAsync(sessionId, telegramUserId, profile, analysisArtifactId, baseRevisionId, cancellationToken);

    private async Task<PublishStyleProfileRevisionResult> PublishCoreAsync(Guid sessionId, long telegramUserId,
        StyleProfile profile, ArtifactId analysisArtifactId, StyleProfileRevisionId? approvedBaseRevision,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (sessionId == Guid.Empty || telegramUserId <= 0 || analysisArtifactId.IsEmpty)
            return new PublishStyleProfileRevisionResult.Rejected(
                "style_profile.publish_invalid", "Publication identifiers must be positive and non-empty.");

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteTransaction transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        StyleProfileIntakeSession? intake = await GetIntakeAsync(
            connection, transaction, sessionId, telegramUserId, cancellationToken);
        if (approvedBaseRevision is { } approvedBase)
        {
            var basis = await GetRevisionAsync(connection, transaction, telegramUserId, approvedBase, cancellationToken);
            if (basis?.Profile.ReferenceAnalysis is null || profile.CaptionAppearance?.OwnerApproval is null
                || profile.Id != basis.Profile.Id || profile.RevisionId == approvedBase
                || new StyleProfile(basis.Profile, profile.RevisionId, profile.CaptionAppearance).Fingerprint != profile.Fingerprint)
                return new PublishStyleProfileRevisionResult.Rejected("style_profile.approval_invalid", "An owned base revision and caption-only owner approval are required.");
            if (intake is not null && (intake.BaseRevisionId != approvedBase || intake.Status != StyleProfileIntakeStatus.Completed))
                return new PublishStyleProfileRevisionResult.Conflict(intake);
            if (intake is null)
            {
                var open = await GetOpenIntakeAsync(connection, transaction, telegramUserId, cancellationToken);
                if (open is not null) return new PublishStyleProfileRevisionResult.Conflict(open);
                // Сессия становится видимой только вместе с завершённой публикацией: worker не может вызвать AI.
                await using SqliteCommand insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT OR IGNORE INTO style_profile_intake_sessions
                      (session_id, telegram_user_id, telegram_chat_id, status, display_name, normalized_name,
                       reference_artifact_id, base_revision_id, created_at, updated_at)
                    SELECT $session, telegram_user_id, telegram_user_id, 2, display_name, normalized_name,
                           $reference, $base, $now, $now
                    FROM style_profiles WHERE profile_id = $profile AND telegram_user_id = $owner;
                    """;
                insert.Parameters.AddWithValue("$session", sessionId.ToString("N"));
                insert.Parameters.AddWithValue("$owner", telegramUserId);
                insert.Parameters.AddWithValue("$profile", profile.Id.ToString());
                insert.Parameters.AddWithValue("$reference", basis.ReferenceArtifactId.ToString());
                insert.Parameters.AddWithValue("$base", approvedBase.ToString());
                insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                    return new PublishStyleProfileRevisionResult.Rejected("style_profile.approval_conflict", "The operation identity is already in use.");
                intake = await GetIntakeAsync(connection, transaction, sessionId, telegramUserId, cancellationToken);
            }
        }
        if (intake is null)
            return new PublishStyleProfileRevisionResult.NotFound();

        if (intake.Status == StyleProfileIntakeStatus.Completed)
        {
            await transaction.RollbackAsync(cancellationToken);
            return await GetExistingPublicationAsync(intake, telegramUserId, profile, analysisArtifactId, cancellationToken);
        }

        if (intake.Status != StyleProfileIntakeStatus.Analyzing)
            return new PublishStyleProfileRevisionResult.Conflict(intake);
        if (intake.Name is null || intake.NormalizedName is null || intake.ReferenceArtifactId is null)
            throw new InvalidOperationException("Analyzing style profile intake is incomplete.");
        if (!await ArtifactExistsAsync(connection, transaction, analysisArtifactId, cancellationToken))
            return new PublishStyleProfileRevisionResult.Rejected(
                "style_profile.analysis_not_found", "Analysis artifact was not found.");

        if (intake.BaseRevisionId is { } baseRevision)
        {
            var basis = await GetRevisionAsync(connection, transaction, telegramUserId, baseRevision, cancellationToken);
            if (basis is null || basis.Profile.Id != profile.Id || basis.ReferenceArtifactId != intake.ReferenceArtifactId)
                return new PublishStyleProfileRevisionResult.Rejected("style_profile.revision_mismatch", "The new revision must retain the owned profile and reference identity.");
        }

        StoredStyleProfileRevision? existingRevision = await GetRevisionAsync(
            connection, transaction, telegramUserId, profile.RevisionId, cancellationToken);
        if (existingRevision is not null
            && existingRevision.Profile.Id == profile.Id
            && string.Equals(existingRevision.Profile.Fingerprint, profile.Fingerprint, StringComparison.Ordinal)
            && existingRevision.AnalysisArtifactId == analysisArtifactId)
        {
            DateTimeOffset selectedAt = DateTimeOffset.UtcNow;
            await using SqliteCommand reuse = connection.CreateCommand();
            reuse.Transaction = transaction;
            reuse.CommandText = """
                INSERT INTO user_style_profile_selections (telegram_user_id, revision_id, selected_at)
                VALUES ($userId, $revisionId, $selectedAt)
                ON CONFLICT (telegram_user_id) DO UPDATE SET
                    revision_id = excluded.revision_id, selected_at = excluded.selected_at;
                UPDATE style_profile_intake_sessions
                SET status = $completedStatus, analysis_artifact_id = $analysisArtifactId,
                    completed_profile_id = $profileId, completed_revision_id = $revisionId,
                    updated_at = $selectedAt
                WHERE session_id = $sessionId AND telegram_user_id = $userId AND status = $analyzingStatus;
                """;
            reuse.Parameters.AddWithValue("$userId", telegramUserId);
            reuse.Parameters.AddWithValue("$profileId", profile.Id.ToString());
            reuse.Parameters.AddWithValue("$revisionId", profile.RevisionId.ToString());
            reuse.Parameters.AddWithValue("$analysisArtifactId", analysisArtifactId.ToString());
            reuse.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
            reuse.Parameters.AddWithValue("$selectedAt", selectedAt.ToString("O"));
            reuse.Parameters.AddWithValue("$completedStatus", (int)StyleProfileIntakeStatus.Completed);
            reuse.Parameters.AddWithValue("$analyzingStatus", (int)StyleProfileIntakeStatus.Analyzing);
            await reuse.ExecuteNonQueryAsync(cancellationToken);
            StoredStyleProfile existingProfile = await GetProfileAsync(
                connection, transaction, telegramUserId, profile.Id, cancellationToken)
                ?? throw new InvalidOperationException("The existing style profile was not found.");
            await transaction.CommitAsync(cancellationToken);
            return new PublishStyleProfileRevisionResult.Existing(
                existingProfile,
                existingRevision,
                new ActiveStyleProfileSelection(
                    telegramUserId, profile.Id, profile.RevisionId, selectedAt));
        }

        StyleProfileId? duplicate = await FindProfileByNameAsync(
            connection, transaction, telegramUserId, intake.NormalizedName, cancellationToken);
        if (duplicate is not null && duplicate.Value != profile.Id)
            return new PublishStyleProfileRevisionResult.DuplicateName(duplicate.Value);

        DateTimeOffset now = DateTimeOffset.UtcNow;
        string profileJson = JsonSerializer.Serialize(profile, JsonOptions);
        try
        {
            await using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO style_profiles (
                    profile_id, telegram_user_id, display_name, normalized_name, created_at)
                SELECT $profileId, $userId, $displayName, $normalizedName, $createdAt WHERE $newProfile = 1;

                INSERT INTO style_profile_revisions (
                    revision_id, profile_id, schema_version, profile_json, fingerprint,
                    reference_artifact_id, analysis_artifact_id, created_at)
                VALUES (
                    $revisionId, $profileId, $schemaVersion, $profileJson, $fingerprint,
                    $referenceArtifactId, $analysisArtifactId, $createdAt);

                INSERT INTO user_style_profile_selections (telegram_user_id, revision_id, selected_at)
                VALUES ($userId, $revisionId, $createdAt)
                ON CONFLICT (telegram_user_id) DO UPDATE SET
                    revision_id = excluded.revision_id,
                    selected_at = excluded.selected_at;
                """;
            command.Parameters.AddWithValue("$profileId", profile.Id.ToString());
            command.Parameters.AddWithValue("$newProfile", intake.BaseRevisionId is null ? 1 : 0);
            command.Parameters.AddWithValue("$revisionId", profile.RevisionId.ToString());
            command.Parameters.AddWithValue("$userId", telegramUserId);
            command.Parameters.AddWithValue("$displayName", intake.Name);
            command.Parameters.AddWithValue("$normalizedName", intake.NormalizedName);
            command.Parameters.AddWithValue("$schemaVersion", profile.SchemaVersion);
            command.Parameters.AddWithValue("$profileJson", profileJson);
            command.Parameters.AddWithValue("$fingerprint", profile.Fingerprint);
            command.Parameters.AddWithValue("$referenceArtifactId", intake.ReferenceArtifactId.Value.ToString());
            command.Parameters.AddWithValue("$analysisArtifactId", analysisArtifactId.ToString());
            command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
            await command.ExecuteNonQueryAsync(cancellationToken);

            await using SqliteCommand completion = connection.CreateCommand();
            completion.Transaction = transaction;
            completion.CommandText = """
                UPDATE style_profile_intake_sessions
                SET status = $completedStatus, analysis_artifact_id = $analysisArtifactId,
                    completed_profile_id = $profileId, completed_revision_id = $revisionId,
                    updated_at = $createdAt
                WHERE session_id = $sessionId AND telegram_user_id = $userId AND status = $analyzingStatus;
                """;
            completion.Parameters.AddWithValue("$completedStatus", (int)StyleProfileIntakeStatus.Completed);
            completion.Parameters.AddWithValue("$analysisArtifactId", analysisArtifactId.ToString());
            completion.Parameters.AddWithValue("$profileId", profile.Id.ToString());
            completion.Parameters.AddWithValue("$revisionId", profile.RevisionId.ToString());
            completion.Parameters.AddWithValue("$createdAt", now.ToString("O"));
            completion.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
            completion.Parameters.AddWithValue("$userId", telegramUserId);
            completion.Parameters.AddWithValue("$analyzingStatus", (int)StyleProfileIntakeStatus.Analyzing);
            if (await completion.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                StyleProfileIntakeSession? actual = await GetIntakeAsync(
                    connection, null, sessionId, telegramUserId, cancellationToken);
                return actual is null
                    ? new PublishStyleProfileRevisionResult.NotFound()
                    : new PublishStyleProfileRevisionResult.Conflict(actual);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 19)
        {
            await transaction.RollbackAsync(cancellationToken);
            StyleProfileId? existing = await FindProfileByNameAsync(
                connection, null, telegramUserId, intake.NormalizedName, cancellationToken);
            if (existing is not null && existing.Value != profile.Id)
                return new PublishStyleProfileRevisionResult.DuplicateName(existing.Value);
            return new PublishStyleProfileRevisionResult.Rejected(
                "style_profile.revision_conflict", "The profile or revision identity is already in use.");
        }

        StoredStyleProfile storedProfile = new(
            profile.Id, telegramUserId, intake.Name, intake.NormalizedName, now);
        StoredStyleProfileRevision revision = new(
            profile, intake.ReferenceArtifactId.Value, analysisArtifactId, now);
        ActiveStyleProfileSelection selection = new(
            telegramUserId, profile.Id, profile.RevisionId, now);
        return new PublishStyleProfileRevisionResult.Created(storedProfile, revision, selection);
    }

    /// <inheritdoc />
    public Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(
        Guid sessionId,
        long telegramUserId,
        string errorCode,
        string errorMessage,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(errorCode) || string.IsNullOrWhiteSpace(errorMessage))
            return Task.FromResult<StyleProfileIntakeUpdateResult>(new StyleProfileIntakeUpdateResult.Rejected(
                "style_profile.error_invalid", "Error code and message cannot be empty."));
        return ChangeIntakeStatusAsync(
            sessionId, telegramUserId, StyleProfileIntakeStatus.Failed,
            errorCode.Trim(), errorMessage.Trim(), cancellationToken);
    }

    /// <inheritdoc />
    public Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(
        Guid sessionId,
        long telegramUserId,
        CancellationToken cancellationToken) =>
        ChangeIntakeStatusAsync(
            sessionId, telegramUserId, StyleProfileIntakeStatus.Cancelled,
            errorCode: null, errorMessage: null, cancellationToken);

    /// <inheritdoc />
    public async Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        return await GetOpenIntakeAsync(connection, null, telegramUserId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = IntakeSelectSql + " WHERE status IN (0, 1, 2) ORDER BY created_at, session_id;";
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<StyleProfileIntakeSession> sessions = [];
        while (await reader.ReadAsync(cancellationToken))
            sessions.Add(ReadIntake(reader));
        return sessions;
    }

    /// <inheritdoc />
    public async Task<StoredStyleProfileRevision?> GetRevisionAsync(
        long telegramUserId,
        StyleProfileRevisionId revisionId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        return await GetRevisionAsync(connection, null, telegramUserId, revisionId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ActiveStyleProfileSelection?> GetActiveAsync(
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        return await GetActiveAsync(connection, null, telegramUserId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<SetActiveStyleProfileResult> SetActiveAsync(
        long telegramUserId,
        StyleProfileRevisionId? revisionId,
        CancellationToken cancellationToken)
    {
        if (telegramUserId <= 0)
            return new SetActiveStyleProfileResult.Rejected(
                "style_profile.user_invalid", "Telegram user ID must be positive.");

        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        ActiveStyleProfileSelection? current = await GetActiveAsync(
            connection, null, telegramUserId, cancellationToken);
        if (revisionId is null)
        {
            if (current is null)
                return new SetActiveStyleProfileResult.AlreadyApplied(null);
            await using SqliteCommand delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM user_style_profile_selections WHERE telegram_user_id = $userId;";
            delete.Parameters.AddWithValue("$userId", telegramUserId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
            return new SetActiveStyleProfileResult.Applied(null);
        }

        if (current?.RevisionId == revisionId.Value)
            return new SetActiveStyleProfileResult.AlreadyApplied(current);

        StoredStyleProfileRevision? revision = await GetRevisionAsync(
            connection, null, telegramUserId, revisionId.Value, cancellationToken);
        if (revision is null)
            return new SetActiveStyleProfileResult.RevisionNotFound();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using SqliteCommand upsert = connection.CreateCommand();
        upsert.CommandText = """
            INSERT INTO user_style_profile_selections (telegram_user_id, revision_id, selected_at)
            VALUES ($userId, $revisionId, $selectedAt)
            ON CONFLICT (telegram_user_id) DO UPDATE SET
                revision_id = excluded.revision_id, selected_at = excluded.selected_at;
            """;
        upsert.Parameters.AddWithValue("$userId", telegramUserId);
        upsert.Parameters.AddWithValue("$revisionId", revisionId.Value.ToString());
        upsert.Parameters.AddWithValue("$selectedAt", now.ToString("O"));
        await upsert.ExecuteNonQueryAsync(cancellationToken);
        return new SetActiveStyleProfileResult.Applied(new ActiveStyleProfileSelection(
            telegramUserId, revision.Profile.Id, revision.Profile.RevisionId, now));
    }

    private async Task<StyleProfileIntakeUpdateResult> ChangeIntakeStatusAsync(
        Guid sessionId,
        long telegramUserId,
        StyleProfileIntakeStatus target,
        string? errorCode,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        StyleProfileIntakeSession? current = await GetIntakeAsync(
            connection, null, sessionId, telegramUserId, cancellationToken);
        if (current is null)
            return new StyleProfileIntakeUpdateResult.NotFound();
        if (current.Status == target)
            return new StyleProfileIntakeUpdateResult.AlreadyApplied(current);
        if (current.Status is StyleProfileIntakeStatus.Completed
            or StyleProfileIntakeStatus.Failed
            or StyleProfileIntakeStatus.Cancelled
            || target == StyleProfileIntakeStatus.Failed && current.Status != StyleProfileIntakeStatus.Analyzing)
            return new StyleProfileIntakeUpdateResult.Conflict(current);

        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE style_profile_intake_sessions
            SET status = $status, error_code = $errorCode, error_message = $errorMessage, updated_at = $updatedAt
            WHERE session_id = $sessionId AND telegram_user_id = $userId AND status IN (0, 1, 2);
            """;
        command.Parameters.AddWithValue("$status", (int)target);
        command.Parameters.AddWithValue("$errorCode", errorCode ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$errorMessage", errorMessage ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        int changed = await command.ExecuteNonQueryAsync(cancellationToken);
        StyleProfileIntakeSession actual =
            (await GetIntakeAsync(connection, null, sessionId, telegramUserId, cancellationToken))!;
        return changed == 1
            ? new StyleProfileIntakeUpdateResult.Updated(actual)
            : new StyleProfileIntakeUpdateResult.Conflict(actual);
    }

    private async Task<PublishStyleProfileRevisionResult> GetExistingPublicationAsync(
        StyleProfileIntakeSession intake,
        long telegramUserId,
        StyleProfile requested,
        ArtifactId analysisArtifactId,
        CancellationToken cancellationToken)
    {
        if (intake.CompletedRevisionId is null || intake.CompletedProfileId is null
            || intake.Name is null || intake.NormalizedName is null
            || intake.ReferenceArtifactId is null || intake.AnalysisArtifactId is null)
            throw new InvalidOperationException("Completed style profile intake is incomplete.");

        StoredStyleProfileRevision? revision = await GetRevisionAsync(
            telegramUserId, intake.CompletedRevisionId.Value, cancellationToken);
        ActiveStyleProfileSelection? selection = await GetActiveAsync(telegramUserId, cancellationToken);
        if (revision is null || selection is null
            || revision.Profile.Id != requested.Id
            || revision.Profile.RevisionId != requested.RevisionId
            || !string.Equals(revision.Profile.Fingerprint, requested.Fingerprint, StringComparison.Ordinal)
            || intake.AnalysisArtifactId.Value != analysisArtifactId)
            return new PublishStyleProfileRevisionResult.Rejected(
                "style_profile.revision_conflict", "The completed publication does not match this request.");

        StoredStyleProfile profile = new(
            requested.Id, telegramUserId, intake.Name, intake.NormalizedName, revision.CreatedAt);
        return new PublishStyleProfileRevisionResult.Existing(profile, revision, selection);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;";
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    private static async Task<bool> ArtifactExistsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        ArtifactId artifactId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM artifacts WHERE artifact_id = $artifactId);";
        command.Parameters.AddWithValue("$artifactId", artifactId.ToString());
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<StyleProfileId?> FindProfileByNameAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long telegramUserId,
        string normalizedName,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT profile_id FROM style_profiles
            WHERE telegram_user_id = $userId AND normalized_name = $normalizedName;
            """;
        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$normalizedName", normalizedName);
        object? value = await command.ExecuteScalarAsync(cancellationToken);
        return value is string id ? new StyleProfileId(Guid.ParseExact(id, "N")) : null;
    }

    private static async Task<StoredStyleProfile?> GetProfileAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long telegramUserId,
        StyleProfileId profileId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT profile_id, telegram_user_id, display_name, normalized_name, created_at
            FROM style_profiles WHERE profile_id = $profileId AND telegram_user_id = $userId;
            """;
        command.Parameters.AddWithValue("$profileId", profileId.ToString());
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredStyleProfile(
                new StyleProfileId(Guid.ParseExact(reader.GetString(0), "N")),
                reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture))
            : null;
    }

    private static async Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = IntakeSelectSql +
            " WHERE telegram_user_id = $userId AND status IN (0, 1, 2) ORDER BY created_at LIMIT 1;";
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadIntake(reader) : null;
    }

    private static async Task<StyleProfileIntakeSession?> GetIntakeAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid sessionId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = IntakeSelectSql +
            " WHERE session_id = $sessionId AND telegram_user_id = $userId;";
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadIntake(reader) : null;
    }

    private static StyleProfileIntakeSession ReadIntake(SqliteDataReader reader) => new(
        Guid.ParseExact(reader.GetString(0), "N"),
        reader.GetInt64(1),
        reader.GetInt64(2),
        (StyleProfileIntakeStatus)reader.GetInt32(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : new ArtifactId(Guid.ParseExact(reader.GetString(6), "N")),
        reader.IsDBNull(7) ? null : new ArtifactId(Guid.ParseExact(reader.GetString(7), "N")),
        reader.IsDBNull(8) ? null : new StyleProfileId(Guid.ParseExact(reader.GetString(8), "N")),
        reader.IsDBNull(9) ? null : new StyleProfileRevisionId(Guid.ParseExact(reader.GetString(9), "N")),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.IsDBNull(11) ? null : reader.GetString(11),
        DateTimeOffset.Parse(reader.GetString(12), CultureInfo.InvariantCulture),
        DateTimeOffset.Parse(reader.GetString(13), CultureInfo.InvariantCulture))
        { BaseRevisionId = reader.IsDBNull(14) ? null : new StyleProfileRevisionId(Guid.ParseExact(reader.GetString(14), "N")) };

    private static async Task<StoredStyleProfileRevision?> GetRevisionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long telegramUserId,
        StyleProfileRevisionId revisionId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT revisions.profile_id, revisions.revision_id, revisions.schema_version,
                   revisions.profile_json, revisions.fingerprint,
                   revisions.reference_artifact_id, revisions.analysis_artifact_id,
                   revisions.created_at
            FROM style_profile_revisions revisions
            INNER JOIN style_profiles profiles ON profiles.profile_id = revisions.profile_id
            WHERE revisions.revision_id = $revisionId AND profiles.telegram_user_id = $userId;
            """;
        command.Parameters.AddWithValue("$revisionId", revisionId.ToString());
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        StyleProfile profile = StyleProfileContractDispatcher.Deserialize(reader.GetString(3))
            is StyleProfileContractResult.Accepted accepted
                ? accepted.Profile
                : throw new InvalidOperationException("Stored style profile JSON is invalid.");
        if (profile.Id.ToString() != reader.GetString(0)
            || profile.RevisionId.ToString() != reader.GetString(1)
            || profile.SchemaVersion != reader.GetInt32(2)
            || !string.Equals(profile.Fingerprint, reader.GetString(4), StringComparison.Ordinal))
            throw new InvalidOperationException("Stored style profile identity does not match its JSON.");

        return new StoredStyleProfileRevision(
            profile,
            new ArtifactId(Guid.ParseExact(reader.GetString(5), "N")),
            new ArtifactId(Guid.ParseExact(reader.GetString(6), "N")),
            DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture));
    }

    private static async Task<ActiveStyleProfileSelection?> GetActiveAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT revisions.profile_id, selections.revision_id, selections.selected_at
            FROM user_style_profile_selections selections
            INNER JOIN style_profile_revisions revisions ON revisions.revision_id = selections.revision_id
            INNER JOIN style_profiles profiles ON profiles.profile_id = revisions.profile_id
            WHERE selections.telegram_user_id = $userId AND profiles.telegram_user_id = $userId;
            """;
        command.Parameters.AddWithValue("$userId", telegramUserId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new ActiveStyleProfileSelection(
            telegramUserId,
            new StyleProfileId(Guid.ParseExact(reader.GetString(0), "N")),
            new StyleProfileRevisionId(Guid.ParseExact(reader.GetString(1), "N")),
            DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture));
    }

    private static bool TryNormalizeName(string? name, out string displayName, out string normalizedName)
    {
        displayName = string.Empty;
        normalizedName = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
            return false;

        string compatibilityNormalized = name.Normalize(NormalizationForm.FormKC);
        StringBuilder builder = new(compatibilityNormalized.Length);
        bool pendingSpace = false;
        foreach (char character in compatibilityNormalized.Trim())
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace)
                builder.Append(' ');
            builder.Append(character);
            pendingSpace = false;
        }

        displayName = builder.ToString();
        if (displayName.Length is < 1 or > 64)
            return false;
        normalizedName = displayName.ToUpperInvariant();
        return true;
    }

    private const string IntakeSelectSql = """
        SELECT session_id, telegram_user_id, telegram_chat_id, status,
               display_name, normalized_name, reference_artifact_id, analysis_artifact_id,
               completed_profile_id, completed_revision_id, error_code, error_message,
               created_at, updated_at, base_revision_id
        FROM style_profile_intake_sessions
        """;
}
