using System.Globalization;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.Storage;

/// <summary>Сохраняет ledger платных попыток vision-анализа в SQLite.</summary>
public sealed class SqliteStyleVisionAttemptStore : IStyleVisionAttemptStore
{
    private readonly string connectionString;

    /// <summary>Создаёт store для указанной строки подключения.</summary>
    /// <param name="connectionString">Непустая строка подключения SQLite; <see langword="null" /> недопустим.</param>
    public SqliteStyleVisionAttemptStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));
        this.connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<StyleVisionCostLedger> GetLedgerAsync(Guid intakeSessionId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT status, actual_cost_usd, completed_at
            FROM style_profile_vision_attempts WHERE session_id = $sessionId;
            """;
        command.Parameters.AddWithValue("$sessionId", intakeSessionId.ToString());
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        decimal total = 0m;
        bool completed = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            string status = reader.GetString(0);
            if (status is not ("started" or "succeeded" or "failed"))
                return new(StyleVisionCostLedgerState.Invalid, null, completed);
            if (status == "started" || reader.IsDBNull(1))
                return new(StyleVisionCostLedgerState.Unknown, null, completed);
            if (!decimal.TryParse(reader.GetString(1), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal cost)
                || cost < 0m || reader.IsDBNull(2))
                return new(StyleVisionCostLedgerState.Invalid, null, completed);
            total += cost;
            completed = true;
        }
        return new(StyleVisionCostLedgerState.Known, total, completed);
    }

    /// <inheritdoc />
    public async Task SaveAsync(StyleVisionAttemptRecord attempt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO style_profile_vision_attempts
              (attempt_id, session_id, attempt_key, estimated_cost_usd,
               prompt_tokens, prompt_cache_hit_tokens, prompt_cache_miss_tokens, completion_tokens,
               actual_cost_usd, status, error_code, safe_diagnostic, provider, model, started_at, completed_at)
            VALUES
              ($attemptId, $sessionId, $attemptKey, $estimated,
               $prompt, $hit, $miss, $completion,
               $actual, $status, $errorCode, $diagnostic, $provider, $model, $startedAt, $completedAt)
            ON CONFLICT(attempt_id) DO UPDATE SET
              prompt_tokens = excluded.prompt_tokens,
              prompt_cache_hit_tokens = excluded.prompt_cache_hit_tokens,
              prompt_cache_miss_tokens = excluded.prompt_cache_miss_tokens,
              completion_tokens = excluded.completion_tokens,
              actual_cost_usd = excluded.actual_cost_usd,
              status = excluded.status,
              error_code = excluded.error_code,
              safe_diagnostic = excluded.safe_diagnostic,
              completed_at = excluded.completed_at;
            """;
        command.Parameters.AddWithValue("$attemptId", attempt.AttemptId.ToString());
        command.Parameters.AddWithValue("$sessionId", attempt.IntakeSessionId.ToString());
        command.Parameters.AddWithValue("$attemptKey", attempt.AttemptKey);
        command.Parameters.AddWithValue("$estimated", Format(attempt.EstimatedCostUsd));
        command.Parameters.AddWithValue("$prompt", Db(attempt.PromptTokens));
        command.Parameters.AddWithValue("$hit", Db(attempt.PromptCacheHitTokens));
        command.Parameters.AddWithValue("$miss", Db(attempt.PromptCacheMissTokens));
        command.Parameters.AddWithValue("$completion", Db(attempt.CompletionTokens));
        command.Parameters.AddWithValue("$actual", attempt.ActualCostUsd is decimal actual ? Format(actual) : DBNull.Value);
        command.Parameters.AddWithValue("$status", attempt.Status);
        command.Parameters.AddWithValue("$errorCode", Db(attempt.ErrorCode));
        command.Parameters.AddWithValue("$diagnostic", Db(attempt.SafeDiagnostic));
        command.Parameters.AddWithValue("$provider", attempt.Provider);
        command.Parameters.AddWithValue("$model", attempt.Model);
        command.Parameters.AddWithValue("$startedAt", attempt.StartedAt.ToString("O"));
        command.Parameters.AddWithValue("$completedAt", attempt.CompletedAt?.ToString("O") ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static object Db(object? value) => value ?? DBNull.Value;
    private static string Format(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
