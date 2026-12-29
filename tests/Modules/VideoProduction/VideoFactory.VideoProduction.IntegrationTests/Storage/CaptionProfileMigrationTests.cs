using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Validation;

namespace VideoFactory.VideoProduction.IntegrationTests.Storage;

public sealed class CaptionProfileMigrationTests
{
    [Fact]
    public async Task ExistingDatabaseCopyPreservesProfilesSelectionsAndJobsAcrossV4Migration()
    {
        string? sourcePath = Environment.GetEnvironmentVariable("CAPTION_MIGRATION_SOURCE");
        if (sourcePath is null) return;
        string directory = Path.Combine(Path.GetTempPath(), $"caption-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, "copy.sqlite");
        string connectionString = new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString();
        try
        {
            await using (SqliteConnection source = new(new SqliteConnectionStringBuilder { DataSource = sourcePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            await using (SqliteConnection copy = new(connectionString))
            {
                await source.OpenAsync();
                await copy.OpenAsync();
                source.BackupDatabase(copy);
            }
            string[] queries = [
                "SELECT revision_id,profile_id,schema_version,profile_json,fingerprint,reference_artifact_id,analysis_artifact_id,created_at FROM style_profile_revisions ORDER BY revision_id",
                "SELECT * FROM style_profiles ORDER BY profile_id",
                "SELECT * FROM user_style_profile_selections ORDER BY telegram_user_id",
                "SELECT * FROM jobs ORDER BY job_id",
                "SELECT * FROM edit_plan_revisions ORDER BY revision_id"
            ];
            string[] before = await SnapshotAsync(connectionString, queries);
            SqliteMigrationRunner runner = new(connectionString);

            await runner.InitializeAsync(CancellationToken.None);
            await runner.InitializeAsync(CancellationToken.None);

            Assert.Equal(before, await SnapshotAsync(connectionString, queries));
            await using SqliteConnection verified = new(connectionString);
            await verified.OpenAsync();
            await using SqliteCommand check = verified.CreateCommand();
            check.CommandText = "PRAGMA foreign_key_check;";
            await using (var rows = await check.ExecuteReaderAsync()) Assert.False(await rows.ReadAsync());
            check.CommandText = "PRAGMA quick_check;";
            Assert.Equal("ok", await check.ExecuteScalarAsync());
            check.CommandText = "SELECT COUNT(*) FROM schema_migrations WHERE version=25;";
            Assert.Equal(1L, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT profile_json FROM style_profile_revisions;";
            await using (var rows = await check.ExecuteReaderAsync())
                while (await rows.ReadAsync())
                    Assert.True(StyleProfileContractDispatcher.Deserialize(rows.GetString(0)) is StyleProfileContractResult.Accepted, "Legacy profile stopped loading.");
            check.CommandText = "SELECT revision_id FROM edit_plan_revisions;";
            List<RevisionId> ids = [];
            await using (var rows = await check.ExecuteReaderAsync())
                while (await rows.ReadAsync()) ids.Add(new RevisionId(Guid.Parse(rows.GetString(0))));
            SqliteEditPlanRevisionStore plans = new(connectionString);
            foreach (RevisionId id in ids)
            {
                var plan = (await plans.GetAsync(id, CancellationToken.None))!;
                Assert.True(string.Equals(plan.PlanHash, EditPlanRevisionIdentity.CalculateHash(plan.Plan, plan.Presentation, plan.Audit), StringComparison.OrdinalIgnoreCase), "Legacy approved plan identity changed.");
            }
            check.CommandText = "UPDATE style_profile_revisions SET profile_json=profile_json;";
            await Assert.ThrowsAsync<SqliteException>(() => check.ExecuteNonQueryAsync());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task<string[]> SnapshotAsync(string connectionString, string[] queries)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync();
        List<string> hashes = [];
        foreach (string query in queries)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = query;
            await using SqliteDataReader reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                for (int column = 0; column < reader.FieldCount; column++)
                {
                    // При отказе теста выводятся только hashes, не содержимое пользовательской БД.
                    hash.AppendData(Encoding.UTF8.GetBytes(reader.IsDBNull(column) ? "<null>" : Convert.ToString(reader.GetValue(column), System.Globalization.CultureInfo.InvariantCulture)!));
                    hash.AppendData([0]);
                }
            hashes.Add(Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        return hashes.ToArray();
    }
}
