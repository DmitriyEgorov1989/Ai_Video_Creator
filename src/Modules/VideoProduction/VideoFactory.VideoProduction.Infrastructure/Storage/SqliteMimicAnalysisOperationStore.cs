using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.Storage;

/// <summary>Сохраняет одноразовые операции Mimic в SQLite.</summary>
public sealed class SqliteMimicAnalysisOperationStore : IMimicAnalysisOperationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly string connectionString;

    /// <summary>Создаёт SQLite store операций Mimic.</summary>
    /// <param name="connectionString">Непустая строка подключения.</param>
    public SqliteMimicAnalysisOperationStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));
        this.connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<BeginMimicAnalysisOperationResult> BeginAsync(
        MimicAnalysisOperationIntent intent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(intent);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT OR IGNORE INTO mimic_analysis_operations (
                operation_key, reference_sha256, analyzer_version, contract_version,
                tool_schema_sha256, status, started_at)
            VALUES ($key, $reference, $analyzer, $contract, $schema, 'started', $startedAt);
            """;
        AddIntentParameters(insert, intent);
        insert.Parameters.AddWithValue("$startedAt", DateTimeOffset.UtcNow.ToString("O"));
        if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1)
            return new BeginMimicAnalysisOperationResult.Started();

        MimicAnalysisOperation existing = await ReadAsync(connection, intent.OperationKey, cancellationToken)
            ?? throw new InvalidOperationException("Mimic operation disappeared after a key conflict.");
        if (existing.Intent != intent)
            throw new InvalidOperationException("Mimic operation key is associated with different immutable inputs.");
        return new BeginMimicAnalysisOperationResult.Existing(existing);
    }

    /// <inheritdoc />
    public async Task CompleteAsync(
        string operationKey,
        ReferenceStyleStructureResult.Succeeded result,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        ArgumentNullException.ThrowIfNull(result);
        string resultJson = JsonSerializer.Serialize(result, JsonOptions);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE mimic_analysis_operations
            SET status = 'succeeded', result_json = $result, completed_at = $completedAt
            WHERE operation_key = $key AND status = 'started';
            """;
        command.Parameters.AddWithValue("$result", resultJson);
        command.Parameters.AddWithValue("$completedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$key", operationKey);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("Mimic operation cannot be completed from its current state.");
    }

    /// <inheritdoc />
    public async Task AbandonAsync(string operationKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);
        await using SqliteConnection connection = await OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM mimic_analysis_operations
            WHERE operation_key = $key AND status = 'started';
            """;
        command.Parameters.AddWithValue("$key", operationKey);
        await command.ExecuteNonQueryAsync(cancellationToken);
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

    private static async Task<MimicAnalysisOperation?> ReadAsync(
        SqliteConnection connection,
        string operationKey,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT reference_sha256, analyzer_version, contract_version, tool_schema_sha256,
                   status, result_json
            FROM mimic_analysis_operations WHERE operation_key = $key;
            """;
        command.Parameters.AddWithValue("$key", operationKey);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        MimicAnalysisOperationIntent intent = new(
            operationKey, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
        MimicAnalysisOperationStatus status = reader.GetString(4) == "succeeded"
            ? MimicAnalysisOperationStatus.Succeeded
            : MimicAnalysisOperationStatus.Started;
        ReferenceStyleStructureResult.Succeeded? result = reader.IsDBNull(5)
            ? null
            : JsonSerializer.Deserialize<ReferenceStyleStructureResult.Succeeded>(reader.GetString(5), JsonOptions)
                ?? throw new InvalidOperationException("Stored Mimic result is invalid.");
        return new MimicAnalysisOperation(intent, status, result);
    }

    private static void AddIntentParameters(SqliteCommand command, MimicAnalysisOperationIntent intent)
    {
        command.Parameters.AddWithValue("$key", intent.OperationKey);
        command.Parameters.AddWithValue("$reference", intent.ReferenceSha256);
        command.Parameters.AddWithValue("$analyzer", intent.AnalyzerVersion);
        command.Parameters.AddWithValue("$contract", intent.ContractVersion);
        command.Parameters.AddWithValue("$schema", intent.ToolSchemaSha256);
    }
}
