using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Jobs.Queue;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.Infrastructure.Queue;

/// <summary>
/// Захватывает Job в SQLite и восстанавливает Job с устаревшим heartbeat.
/// </summary>
public sealed class SqliteJobWorkQueue : IJobWorkQueue, IJobAiWaitStore
{
    private readonly string connectionString;
    private readonly SqliteJobStateStore stateStore;
    private readonly TimeProvider timeProvider;

    /// <summary>
    /// Создаёт SQLite queue.
    /// </summary>
    /// <param name="connectionString">Непустая строка подключения; null недопустим.</param>
    /// <param name="timeProvider">Часы аренды и ожидания; null означает системные часы.</param>
    public SqliteJobWorkQueue(string connectionString, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));
        }

        this.connectionString = connectionString;
        stateStore = new SqliteJobStateStore(connectionString);
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<bool> TryWaitAsync(JobId jobId, ProductionStage stage, string workerId,
        AiOperationReference operation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE jobs SET status = $waiting, lease_owner = NULL, heartbeat_at = NULL, updated_at = $now
            WHERE job_id = $job AND stage = $stage AND status = $running AND lease_owner = $worker
                AND cleanup_started_at IS NULL
                AND EXISTS (SELECT 1 FROM ai_operation_attempts WHERE operation_key = $key AND attempt_number = $attempt
                    AND status = 'completed' AND failure_kind IN ('QuotaExceeded', 'AuthenticationRequired'));
            """;
        command.Parameters.AddWithValue("$waiting", (int)JobStatus.WaitingForAi);
        command.Parameters.AddWithValue("$running", (int)JobStatus.Running);
        command.Parameters.AddWithValue("$job", jobId.ToString());
        command.Parameters.AddWithValue("$stage", (int)stage);
        command.Parameters.AddWithValue("$worker", workerId);
        command.Parameters.AddWithValue("$key", operation.Key);
        command.Parameters.AddWithValue("$attempt", operation.AttemptNumber);
        command.Parameters.AddWithValue("$now", timeProvider.GetUtcNow().ToString("O"));
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }
        command.CommandText = """
            INSERT INTO job_ai_waits(job_id, stage, operation_key, attempt_number) VALUES ($job, $stage, $key, $attempt)
            ON CONFLICT(job_id) DO UPDATE SET stage = excluded.stage, operation_key = excluded.operation_key, attempt_number = excluded.attempt_number;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // Условие используется и при выборе, и при захвате: ожидание не должно превращаться в обход аренды.
    private const string ReadyAiWaitSql = """
        (status = $waitingStatus AND (EXISTS (SELECT 1 FROM job_cancellation_requests c WHERE c.job_id = jobs.job_id) OR EXISTS (
            SELECT 1 FROM job_ai_waits w JOIN ai_operation_attempts a
                ON a.operation_key = w.operation_key AND a.attempt_number = w.attempt_number
            WHERE w.job_id = jobs.job_id AND w.stage = jobs.stage AND a.status = 'completed'
                AND ((a.failure_kind = 'QuotaExceeded' AND a.retry_at IS NOT NULL AND julianday(a.retry_at) <= julianday($now))
                    OR (a.failure_kind = 'AuthenticationRequired' AND a.authentication_confirmed = 1)))))
        """;

    /// <inheritdoc />
    public async Task<JobCreationRecord?> TryClaimNextAsync(
        string workerId,
        TimeSpan leaseTimeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workerId))
        {
            throw new ArgumentException("Worker ID cannot be empty.", nameof(workerId));
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        DateTimeOffset staleBefore = now - leaseTimeout;

        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using SqliteCommand select = connection.CreateCommand();
        select.Transaction = transaction;
        select.CommandText =
            $"""
            SELECT job_id
            FROM jobs
            WHERE status = $queuedStatus
             OR (status = $runningStatus AND
                    (lease_owner = $workerId OR heartbeat_at IS NULL OR heartbeat_at < $staleBefore))
             OR {ReadyAiWaitSql}
            ORDER BY created_at;
            """;
        select.Parameters.AddWithValue("$queuedStatus", (int)JobStatus.Queued);
        select.Parameters.AddWithValue("$waitingStatus", (int)JobStatus.WaitingForAi);
        select.Parameters.AddWithValue("$now", now.ToString("O"));
        select.Parameters.AddWithValue("$runningStatus", (int)JobStatus.Running);
        select.Parameters.AddWithValue("$workerId", workerId);
        select.Parameters.AddWithValue("$staleBefore", staleBefore.ToString("O"));

        string? jobId = null;
        await using (SqliteDataReader reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                jobId = reader.GetString(0);
            }
        }

        if (jobId is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            $"""
            UPDATE jobs
            SET status = CASE WHEN status IN ($queuedStatus, $waitingStatus)
                              THEN $runningStatus ELSE status END,
                lease_owner = $workerId,
                heartbeat_at = $heartbeatAt,
                updated_at = $updatedAt
            WHERE job_id = $jobId
              AND (
                  status = $queuedStatus
                   OR (status = $runningStatus AND
                       (lease_owner = $workerId OR heartbeat_at IS NULL OR heartbeat_at < $staleBefore))
                   OR {ReadyAiWaitSql}
              );
            """;
        update.Parameters.AddWithValue("$queuedStatus", (int)JobStatus.Queued);
        update.Parameters.AddWithValue("$waitingStatus", (int)JobStatus.WaitingForAi);
        update.Parameters.AddWithValue("$now", now.ToString("O"));
        update.Parameters.AddWithValue("$runningStatus", (int)JobStatus.Running);
        update.Parameters.AddWithValue("$workerId", workerId);
        update.Parameters.AddWithValue("$heartbeatAt", now.ToString("O"));
        update.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
        update.Parameters.AddWithValue("$jobId", jobId);
        update.Parameters.AddWithValue("$staleBefore", staleBefore.ToString("O"));

        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            await transaction.RollbackAsync(cancellationToken);
            return null;
        }

        await transaction.CommitAsync(cancellationToken);
        return await stateStore.GetAsync(
            new JobId(Guid.Parse(jobId)),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryHeartbeatAsync(
        JobId jobId,
        string workerId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE jobs
            SET heartbeat_at = $heartbeatAt,
                updated_at = $updatedAt
            WHERE job_id = $jobId
              AND status = $runningStatus
              AND lease_owner = $workerId;
            """;
        string now = timeProvider.GetUtcNow().ToString("O");
        command.Parameters.AddWithValue("$heartbeatAt", now);
        command.Parameters.AddWithValue("$updatedAt", now);
        command.Parameters.AddWithValue("$jobId", jobId.ToString());
        command.Parameters.AddWithValue("$runningStatus", (int)JobStatus.Running);
        command.Parameters.AddWithValue("$workerId", workerId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
