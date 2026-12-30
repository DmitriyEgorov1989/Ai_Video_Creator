using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Ai;

namespace VideoFactory.VideoProduction.Infrastructure.Storage;

/// <summary>Хранит регистрацию и подтверждённый итог AI-операции в SQLite.</summary>
public sealed class SqliteAiOperationStore : IAiOperationStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly string connectionString;

    /// <inheritdoc />
    public async Task<bool> TryResumeAsync(string key, int expectedAttemptNumber, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ai_operation_attempts(operation_key, attempt_number, status, started_at)
            SELECT operation_key, attempt_number + 1, 'started', $now
            FROM ai_operation_attempts
            WHERE operation_key = $key AND attempt_number = $attempt AND status = 'completed'
                AND ((failure_kind = 'QuotaExceeded' AND retry_at IS NOT NULL AND julianday(retry_at) <= julianday($now))
                    OR (failure_kind = 'AuthenticationRequired' AND authentication_confirmed = 1))
                AND attempt_number = (SELECT MAX(attempt_number) FROM ai_operation_attempts WHERE operation_key = $key)
            ON CONFLICT(operation_key, attempt_number) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$attempt", expectedAttemptNumber);
        command.Parameters.AddWithValue("$now", now.ToUniversalTime().ToString("O"));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> ConfirmAuthenticationAsync(string key, int expectedAttemptNumber, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ai_operation_attempts SET authentication_confirmed = 1
            WHERE operation_key = $key AND attempt_number = $attempt AND status = 'completed'
                AND failure_kind = 'AuthenticationRequired'
                AND attempt_number = (SELECT MAX(attempt_number) FROM ai_operation_attempts WHERE operation_key = $key);
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$attempt", expectedAttemptNumber);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AiOperation>> GetHistoryAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status, result_json, attempt_number FROM ai_operation_attempts WHERE operation_key = $key ORDER BY attempt_number;";
        command.Parameters.AddWithValue("$key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<AiOperation>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadOperation(reader, key));
        return result;
    }

    /// <inheritdoc />
    public async Task CompleteAttemptAsync(string key, int attemptNumber, AiReply reply, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(reply);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE ai_operation_attempts SET status = 'completed', result_json = $result, completed_at = $now,
                failure_kind = $failure, retry_at = $retry
            WHERE operation_key = $key AND attempt_number = $attempt AND status = 'started';
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$attempt", attemptNumber);
        command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(reply, JsonOptions));
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$failure", (object?)reply.Failure?.Kind.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$retry", (object?)reply.Failure?.RetryAtUtc?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Создаёт хранилище; строка подключения не допускает null или пустое значение.</summary>
    public SqliteAiOperationStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        this.connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<AiOperation?> TryBeginAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ai_operations (operation_key, status, started_at)
            VALUES ($key, 'started', $startedAt)
            ON CONFLICT(operation_key) DO NOTHING;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$startedAt", DateTimeOffset.UtcNow.ToString("O"));
        var created = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (created)
        {
            command.CommandText = """
                INSERT INTO ai_operation_attempts(operation_key, attempt_number, status, started_at)
                VALUES ($key, 1, 'started', $startedAt);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        if (created) return null;
        return await ReadAsync(connection, key, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>Первый подтверждённый итог неизменяем; повторное завершение не меняет сохранённую запись.</remarks>
    public Task CompleteAsync(string key, AiReply reply, CancellationToken cancellationToken) =>
        CompleteAttemptAsync(key, 1, reply, cancellationToken);

    private static async Task<AiOperation> ReadAsync(SqliteConnection connection, string key, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status, result_json, attempt_number FROM ai_operation_attempts WHERE operation_key = $key ORDER BY attempt_number DESC LIMIT 1;";
        command.Parameters.AddWithValue("$key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("AI operation disappeared after a key conflict.");
        return ReadOperation(reader, key);
    }

    private static AiOperation ReadOperation(SqliteDataReader reader, string key)
    {
        var status = reader.GetString(0) == "started" ? AiOperationStatus.Started : AiOperationStatus.Completed;
        AiReply? reply = reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<AiReply>(reader.GetString(1), JsonOptions)
            ?? throw new InvalidOperationException("Stored AI result is invalid.");
        return new(key, status, reply, reader.GetInt32(2));
    }
}
