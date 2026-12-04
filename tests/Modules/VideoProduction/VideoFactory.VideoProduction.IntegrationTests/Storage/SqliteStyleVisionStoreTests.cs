using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.IntegrationTests.Storage;

public sealed class SqliteStyleVisionStoreTests
{
    [Fact]
    public async Task Migration19CreatesVisionTablesAndCanRunAgain()
    {
        string path = Path.Combine(Path.GetTempPath(), $"style-vision-migration-{Guid.NewGuid():N}.sqlite");
        string connectionString = $"Data Source={path};Pooling=False";
        try
        {
            SqliteMigrationRunner runner = new(connectionString);
            await runner.InitializeAsync(CancellationToken.None);
            await runner.InitializeAsync(CancellationToken.None);

            await using SqliteConnection connection = new(connectionString);
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM schema_migrations WHERE version = 19),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'style_profile_vision_attempts'),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'style_profile_vision_approvals');
                """;
            await using SqliteDataReader reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task RestartPreservesApprovalAndUnknownStartedAttemptBlocksRetry()
    {
        string path = Path.Combine(Path.GetTempPath(), $"style-vision-restart-{Guid.NewGuid():N}.sqlite");
        string connectionString = $"Data Source={path};Pooling=False";
        Guid sessionId = Guid.NewGuid();
        try
        {
            await new SqliteMigrationRunner(connectionString).InitializeAsync(CancellationToken.None);
            await InsertIntakeAsync(connectionString, sessionId);
            SqliteStyleVisionApprovalStore approvals = new(connectionString);
            StyleVisionApproval pending = await approvals.SavePendingAsync(
                sessionId, 123, 0.02m, 0m, 0.01m, CancellationToken.None);
            Assert.True(await approvals.ResolveAsync(
                sessionId, 123, pending.Version, StyleVisionApprovalDecision.Approve, CancellationToken.None));
            SqliteStyleVisionAttemptStore attempts = new(connectionString);
            await attempts.SaveAsync(new StyleVisionAttemptRecord(
                Guid.NewGuid(), sessionId, $"{sessionId:N}:analysis", 0.02m,
                null, null, null, null, null, "started", null, null,
                "deepseek", "deepseek-flash", DateTimeOffset.UtcNow, null), CancellationToken.None);

            StyleVisionApproval? restoredApproval = await new SqliteStyleVisionApprovalStore(connectionString)
                .FindAsync(sessionId, CancellationToken.None);
            StyleVisionCostLedger restoredLedger = await new SqliteStyleVisionAttemptStore(connectionString)
                .GetLedgerAsync(sessionId, CancellationToken.None);

            Assert.Equal(StyleVisionApprovalStatus.Approved, restoredApproval!.Status);
            Assert.Equal(0.02m, restoredApproval.EstimatedCostUsd);
            Assert.Equal(StyleVisionCostLedgerState.Unknown, restoredLedger.State);
            Assert.Null(restoredLedger.ActualCostUsd);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CompletedAttemptIsUpdatedIdempotentlyAndRestoredWithKnownCost()
    {
        string path = Path.Combine(Path.GetTempPath(), $"style-vision-completed-{Guid.NewGuid():N}.sqlite");
        string connectionString = $"Data Source={path};Pooling=False";
        Guid sessionId = Guid.NewGuid();
        try
        {
            await new SqliteMigrationRunner(connectionString).InitializeAsync(CancellationToken.None);
            await InsertIntakeAsync(connectionString, sessionId);
            SqliteStyleVisionAttemptStore store = new(connectionString);
            StyleVisionAttemptRecord started = new(
                Guid.NewGuid(), sessionId, $"{sessionId:N}:analysis", 0.02m,
                null, null, null, null, null, "started", null, null,
                "deepseek", "deepseek-flash", DateTimeOffset.UtcNow, null);
            await store.SaveAsync(started, CancellationToken.None);
            StyleVisionAttemptRecord succeeded = started with
            {
                PromptTokens = 10,
                PromptCacheHitTokens = 2,
                PromptCacheMissTokens = 8,
                CompletionTokens = 2,
                ActualCostUsd = 0.003m,
                Status = "succeeded",
                CompletedAt = DateTimeOffset.UtcNow,
                Analysis = new StyleVisionAnalysis(
                    new StyleCategory<CaptionLayout>(CaptionLayout.LowerThird, 0.9m),
                    new StyleCategory<PaletteStyle>(PaletteStyle.Warm, 0.8m),
                    new StyleCategory<TransitionKind>(TransitionKind.Cut, 0.95m),
                    new StyleCategory<VisualHookKind>(VisualHookKind.ProductReveal, 0.75m))
            };
            await store.SaveAsync(succeeded, CancellationToken.None);
            await store.SaveAsync(succeeded, CancellationToken.None);

            StyleVisionCostLedger restored = await new SqliteStyleVisionAttemptStore(connectionString)
                .GetLedgerAsync(sessionId, CancellationToken.None);
            StyleVisionAttemptRecord? restoredAttempt = await new SqliteStyleVisionAttemptStore(connectionString)
                .FindSucceededAsync(sessionId, CancellationToken.None);
            await using SqliteConnection connection = new(connectionString);
            await connection.OpenAsync();
            await using SqliteCommand count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM style_profile_vision_attempts WHERE session_id = $sessionId;";
            count.Parameters.AddWithValue("$sessionId", sessionId.ToString());

            Assert.Equal(StyleVisionCostLedgerState.Known, restored.State);
            Assert.Equal(0.003m, restored.ActualCostUsd);
            Assert.True(restored.HasCompletedAttempt);
            Assert.Equal(PaletteStyle.Warm, restoredAttempt!.Analysis!.Palette.Value);
            Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static async Task InsertIntakeAsync(string connectionString, Guid sessionId)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO style_profile_intake_sessions
              (session_id, telegram_user_id, telegram_chat_id, status, created_at, updated_at)
            VALUES ($sessionId, 123, 456, 2, $now, $now);
            """;
        command.Parameters.AddWithValue("$sessionId", sessionId.ToString());
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }
}
