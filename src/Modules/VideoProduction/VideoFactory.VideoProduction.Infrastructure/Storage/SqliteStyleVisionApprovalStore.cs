using System.Globalization;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.Storage;

/// <summary>Сохраняет версионные подтверждения стоимости vision-анализа в SQLite.</summary>
public sealed class SqliteStyleVisionApprovalStore : IStyleVisionApprovalStore
{
    private readonly string connectionString;

    /// <summary>Создаёт store для указанной строки подключения.</summary>
    /// <param name="connectionString">Непустая строка подключения SQLite; <see langword="null" /> недопустим.</param>
    public SqliteStyleVisionApprovalStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));
        this.connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<StyleVisionApproval?> FindAsync(Guid intakeSessionId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await FindAsync(connection, null, intakeSessionId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<StyleVisionApproval> SavePendingAsync(
        Guid intakeSessionId,
        long telegramUserId,
        decimal estimatedCostUsd,
        decimal accumulatedActualCostUsd,
        decimal limitUsd,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        StyleVisionApproval? current = await FindAsync(connection, transaction, intakeSessionId, cancellationToken);
        if (current is { Status: StyleVisionApprovalStatus.Pending }
            && current.TelegramUserId == telegramUserId
            && current.EstimatedCostUsd == estimatedCostUsd
            && current.AccumulatedActualCostUsd == accumulatedActualCostUsd
            && current.LimitUsd == limitUsd)
        {
            await transaction.CommitAsync(cancellationToken);
            return current;
        }
        if (current is { Status: StyleVisionApprovalStatus.Pending })
        {
            await ResolvePendingAsync(connection, transaction, intakeSessionId, current.Version, "Rejected", cancellationToken);
        }

        StyleVisionApproval approval = new(
            Guid.NewGuid(), intakeSessionId, telegramUserId, (current?.Version ?? 0) + 1,
            estimatedCostUsd, accumulatedActualCostUsd, limitUsd,
            StyleVisionApprovalStatus.Pending, DateTimeOffset.UtcNow, null);
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO style_profile_vision_approvals
              (approval_id, session_id, telegram_user_id, version, estimated_cost_usd,
               accumulated_actual_cost_usd, limit_usd, status, created_at, decided_at)
            VALUES ($approvalId, $sessionId, $userId, $version, $estimated,
                    $accumulated, $limit, 'Pending', $createdAt, NULL);
            """;
        command.Parameters.AddWithValue("$approvalId", approval.ApprovalId.ToString());
        command.Parameters.AddWithValue("$sessionId", intakeSessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$version", approval.Version);
        command.Parameters.AddWithValue("$estimated", Format(estimatedCostUsd));
        command.Parameters.AddWithValue("$accumulated", Format(accumulatedActualCostUsd));
        command.Parameters.AddWithValue("$limit", Format(limitUsd));
        command.Parameters.AddWithValue("$createdAt", approval.CreatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return approval;
    }

    /// <inheritdoc />
    public async Task<bool> ResolveAsync(
        Guid intakeSessionId,
        long telegramUserId,
        int version,
        StyleVisionApprovalDecision decision,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE style_profile_vision_approvals
            SET status = $status, decided_at = $decidedAt
            WHERE session_id = $sessionId AND telegram_user_id = $userId
              AND version = $version AND status = 'Pending';
            """;
        command.Parameters.AddWithValue("$status", decision == StyleVisionApprovalDecision.Approve ? "Approved" : "Rejected");
        command.Parameters.AddWithValue("$decidedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", intakeSessionId.ToString("N"));
        command.Parameters.AddWithValue("$userId", telegramUserId);
        command.Parameters.AddWithValue("$version", version);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<StyleVisionApproval?> FindAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Guid intakeSessionId,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT approval_id, telegram_user_id, version, estimated_cost_usd,
                   accumulated_actual_cost_usd, limit_usd, status, created_at, decided_at
            FROM style_profile_vision_approvals
            WHERE session_id = $sessionId ORDER BY version DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$sessionId", intakeSessionId.ToString("N"));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new StyleVisionApproval(
            Guid.Parse(reader.GetString(0)), intakeSessionId, reader.GetInt64(1), reader.GetInt32(2),
            Parse(reader.GetString(3)), Parse(reader.GetString(4)), Parse(reader.GetString(5)),
            Enum.Parse<StyleVisionApprovalStatus>(reader.GetString(6)),
            DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
            reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture));
    }

    private static async Task ResolvePendingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Guid intakeSessionId,
        int version,
        string status,
        CancellationToken cancellationToken)
    {
        await using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE style_profile_vision_approvals SET status = $status, decided_at = $decidedAt
            WHERE session_id = $sessionId AND version = $version AND status = 'Pending';
            """;
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$decidedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$sessionId", intakeSessionId.ToString("N"));
        command.Parameters.AddWithValue("$version", version);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Format(decimal value) => value.ToString(CultureInfo.InvariantCulture);
    private static decimal Parse(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);
}
