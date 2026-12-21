using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Domain.Identifiers;

namespace VideoFactory.VideoProduction.Infrastructure.Storage;

/// <summary>Сохраняет delivery receipts в SQLite.</summary>
public sealed class SqliteDeliveryReceiptStore : IDeliveryReceiptStore
{
    private readonly string connectionString;

    /// <summary>Создаёт store delivery receipts.</summary>
    public SqliteDeliveryReceiptStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentException("SQLite connection string cannot be empty.", nameof(connectionString));
        this.connectionString = connectionString;
    }

    /// <inheritdoc />
    public async Task<DeliveryReceipt?> FindConfirmedAsync(JobId jobId, VariantId variantId, ArtifactId artifactId,
        long recipientId, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT receipt_id, remote_message_id, error_code, error_message, uploaded_sha256, uploaded_size_bytes
            FROM delivery_receipts
            WHERE job_id = $jobId AND variant_id = $variantId AND artifact_id = $artifactId
              AND recipient_id = $recipientId AND status = 'succeeded' AND receipt_format_version = 2
            ORDER BY created_at DESC, receipt_id DESC LIMIT 1;
            """;
        command.Parameters.AddWithValue("$jobId", jobId.ToString());
        command.Parameters.AddWithValue("$variantId", variantId.ToString());
        command.Parameters.AddWithValue("$artifactId", artifactId.ToString());
        command.Parameters.AddWithValue("$recipientId", recipientId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || !Guid.TryParse(reader.GetString(0), out Guid receiptId)) return null;
        return new DeliveryReceipt(receiptId, jobId, variantId, artifactId, recipientId,
            reader.IsDBNull(1) ? null : reader.GetString(1), "succeeded",
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetInt64(5));
    }

    /// <inheritdoc />
    public async Task<DeliveryIntentStart> TryStartAsync(
        DeliveryIntent intent,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using SqliteCommand succeeded = connection.CreateCommand();
        succeeded.Transaction = transaction;
        succeeded.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM delivery_receipts
                WHERE job_id = $jobId AND variant_id = $variantId
                  AND artifact_id = $artifactId AND recipient_id = $recipientId
                  AND status = 'succeeded'
                  AND (receipt_format_version = 1 OR (
                      receipt_format_version = 2
                      AND length(uploaded_sha256) = 64
                      AND uploaded_sha256 NOT GLOB '*[^0-9A-Fa-f]*'
                      AND lower(uploaded_sha256) = lower($expectedSha256)
                      AND uploaded_size_bytes = $expectedSizeBytes)));
            """;
        AddIdentityParameters(succeeded, intent);
        succeeded.Parameters.AddWithValue("$expectedSha256", intent.ExpectedSha256);
        succeeded.Parameters.AddWithValue("$expectedSizeBytes", intent.ExpectedSizeBytes);
        if (Convert.ToInt64(await succeeded.ExecuteScalarAsync(cancellationToken)) == 1)
        {
            await transaction.CommitAsync(cancellationToken);
            return new DeliveryIntentStart.AlreadySucceeded();
        }

        await using SqliteCommand pending = connection.CreateCommand();
        pending.Transaction = transaction;
        pending.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM delivery_receipts
                WHERE job_id = $jobId AND variant_id = $variantId
                  AND artifact_id = $artifactId AND recipient_id = $recipientId
                  AND status = 'sending');
            """;
        AddIdentityParameters(pending, intent);
        if (Convert.ToInt64(await pending.ExecuteScalarAsync(cancellationToken)) == 1)
        {
            await transaction.CommitAsync(cancellationToken);
            return new DeliveryIntentStart.DeliveryUncertain();
        }

        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO delivery_receipts (
                receipt_id, job_id, variant_id, artifact_id, recipient_id,
                status, receipt_format_version, created_at)
            VALUES ($receiptId, $jobId, $variantId, $artifactId, $recipientId,
                    'sending', 2, $createdAt);
            """;
        AddIdentityParameters(insert, intent);
        insert.Parameters.AddWithValue("$receiptId", intent.ReceiptId.ToString());
        insert.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DeliveryIntentStart.Started();
    }

    /// <inheritdoc />
    public async Task<DeliveryIntentStart> TryStartRepeatAsync(
        DeliveryIntent intent,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using SqliteCommand pending = connection.CreateCommand();
        pending.Transaction = transaction;
        pending.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM delivery_receipts
                WHERE job_id = $jobId AND variant_id = $variantId
                  AND artifact_id = $artifactId AND recipient_id = $recipientId
                  AND status = 'sending');
            """;
        AddIdentityParameters(pending, intent);
        if (Convert.ToInt64(await pending.ExecuteScalarAsync(cancellationToken)) == 1)
        {
            await transaction.CommitAsync(cancellationToken);
            return new DeliveryIntentStart.DeliveryUncertain();
        }

        await using SqliteCommand insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO delivery_receipts (
                receipt_id, job_id, variant_id, artifact_id, recipient_id,
                status, receipt_format_version, created_at)
            VALUES ($receiptId, $jobId, $variantId, $artifactId, $recipientId,
                    'sending', 2, $createdAt);
            """;
        AddIdentityParameters(insert, intent);
        insert.Parameters.AddWithValue("$receiptId", intent.ReceiptId.ToString());
        insert.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new DeliveryIntentStart.Started();
    }

    /// <inheritdoc />
    public async Task CompleteAsync(DeliveryReceipt receipt, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            UPDATE delivery_receipts
            SET remote_message_id = $remoteMessageId, status = $status,
                error_code = $errorCode, error_message = $errorMessage,
                uploaded_sha256 = $uploadedSha256, uploaded_size_bytes = $uploadedSizeBytes
            WHERE receipt_id = $receiptId AND status = 'sending';
            """;
        command.Parameters.AddWithValue("$receiptId", receipt.ReceiptId.ToString());
        command.Parameters.AddWithValue("$remoteMessageId", (object?)receipt.RemoteMessageId ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", receipt.Status);
        command.Parameters.AddWithValue("$errorCode", (object?)receipt.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$errorMessage", (object?)receipt.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$uploadedSha256", (object?)receipt.UploadedSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$uploadedSizeBytes", (object?)receipt.UploadedSizeBytes ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<DeliveryReconciliationResult> ReconcileAsync(
        DeliveryReconciliation reconciliation,
        CancellationToken cancellationToken)
    {
        if (reconciliation.ReceiptId == Guid.Empty || string.IsNullOrWhiteSpace(reconciliation.Reason))
            return DeliveryReconciliationResult.InvalidEvidence;

        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using SqliteCommand read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = """
            SELECT r.status, a.sha256, a.size_bytes
            FROM delivery_receipts r
            INNER JOIN artifacts a ON a.artifact_id = r.artifact_id
            WHERE r.receipt_id = $receiptId;
            """;
        read.Parameters.AddWithValue("$receiptId", reconciliation.ReceiptId.ToString());
        await using SqliteDataReader reader = await read.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return DeliveryReconciliationResult.NotFound;
        }

        string status = reader.GetString(0);
        string artifactSha256 = reader.GetString(1);
        long artifactSizeBytes = reader.GetInt64(2);
        await reader.DisposeAsync();
        if (status != "sending")
        {
            await transaction.CommitAsync(cancellationToken);
            return DeliveryReconciliationResult.AlreadyReconciled;
        }

        bool confirmed = reconciliation.Resolution == DeliveryReconciliationResolution.Confirmed;
        bool valid = confirmed
            ? !string.IsNullOrWhiteSpace(reconciliation.RemoteMessageId)
              && reconciliation.UploadedSha256 is { Length: 64 }
              && reconciliation.UploadedSha256.All(Uri.IsHexDigit)
              && string.Equals(reconciliation.UploadedSha256, artifactSha256, StringComparison.OrdinalIgnoreCase)
              && reconciliation.UploadedSizeBytes == artifactSizeBytes
            : reconciliation.Resolution == DeliveryReconciliationResolution.Failed
              && reconciliation.RemoteMessageId is null
              && reconciliation.UploadedSha256 is null
              && reconciliation.UploadedSizeBytes is null;
        if (!valid)
        {
            await transaction.CommitAsync(cancellationToken);
            return DeliveryReconciliationResult.InvalidEvidence;
        }

        await using SqliteCommand update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE delivery_receipts
            SET remote_message_id = $remoteMessageId,
                status = $status,
                error_code = $errorCode,
                error_message = $errorMessage,
                uploaded_sha256 = $uploadedSha256,
                uploaded_size_bytes = $uploadedSizeBytes
            WHERE receipt_id = $receiptId AND status = 'sending';
            """;
        update.Parameters.AddWithValue("$receiptId", reconciliation.ReceiptId.ToString());
        update.Parameters.AddWithValue("$remoteMessageId", (object?)reconciliation.RemoteMessageId ?? DBNull.Value);
        update.Parameters.AddWithValue("$status", confirmed ? "succeeded" : "failed");
        update.Parameters.AddWithValue(
            "$errorCode",
            confirmed ? "delivery.manually_confirmed" : "delivery.manually_not_delivered");
        update.Parameters.AddWithValue("$errorMessage", reconciliation.Reason);
        update.Parameters.AddWithValue("$uploadedSha256", (object?)reconciliation.UploadedSha256 ?? DBNull.Value);
        update.Parameters.AddWithValue("$uploadedSizeBytes", (object?)reconciliation.UploadedSizeBytes ?? DBNull.Value);
        int changed = await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed == 1
            ? DeliveryReconciliationResult.Reconciled
            : DeliveryReconciliationResult.AlreadyReconciled;
    }

    /// <inheritdoc />
    public async Task AppendAsync(DeliveryReceipt receipt, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO delivery_receipts (
                receipt_id, job_id, variant_id, artifact_id, recipient_id,
                remote_message_id, status, error_code, error_message,
                uploaded_sha256, uploaded_size_bytes, receipt_format_version, created_at)
            VALUES ($receiptId, $jobId, $variantId, $artifactId, $recipientId,
                    $remoteMessageId, $status, $errorCode, $errorMessage,
                    $uploadedSha256, $uploadedSizeBytes, 2, $createdAt);
            """;
        command.Parameters.AddWithValue("$receiptId", receipt.ReceiptId.ToString());
        command.Parameters.AddWithValue("$jobId", receipt.JobId.ToString());
        command.Parameters.AddWithValue("$variantId", receipt.VariantId.ToString());
        command.Parameters.AddWithValue("$artifactId", receipt.ArtifactId.ToString());
        command.Parameters.AddWithValue("$recipientId", receipt.RecipientId);
        command.Parameters.AddWithValue("$remoteMessageId", (object?)receipt.RemoteMessageId ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", receipt.Status);
        command.Parameters.AddWithValue("$errorCode", (object?)receipt.ErrorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$errorMessage", (object?)receipt.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$uploadedSha256", (object?)receipt.UploadedSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$uploadedSizeBytes", (object?)receipt.UploadedSizeBytes ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> HasSucceededAsync(
        JobId jobId,
        VariantId variantId,
        ArtifactId artifactId,
        long recipientId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM delivery_receipts r
                INNER JOIN artifacts a ON a.artifact_id = r.artifact_id
                WHERE r.job_id = $jobId AND r.variant_id = $variantId
                  AND r.artifact_id = $artifactId AND r.recipient_id = $recipientId
                  AND r.status = 'succeeded'
                  AND (r.receipt_format_version = 1 OR (
                      r.receipt_format_version = 2
                      AND length(r.uploaded_sha256) = 64
                      AND r.uploaded_sha256 NOT GLOB '*[^0-9A-Fa-f]*'
                      AND lower(r.uploaded_sha256) = lower(a.sha256)
                      AND r.uploaded_size_bytes = a.size_bytes)));
            """;
        command.Parameters.AddWithValue("$jobId", jobId.ToString());
        command.Parameters.AddWithValue("$variantId", variantId.ToString());
        command.Parameters.AddWithValue("$artifactId", artifactId.ToString());
        command.Parameters.AddWithValue("$recipientId", recipientId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    /// <inheritdoc />
    public async Task<bool> HasUncertainAsync(
        JobId jobId,
        VariantId variantId,
        ArtifactId artifactId,
        long recipientId,
        CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM delivery_receipts
                WHERE job_id = $jobId AND variant_id = $variantId
                  AND artifact_id = $artifactId AND recipient_id = $recipientId
                  AND status = 'sending');
            """;
        command.Parameters.AddWithValue("$jobId", jobId.ToString());
        command.Parameters.AddWithValue("$variantId", variantId.ToString());
        command.Parameters.AddWithValue("$artifactId", artifactId.ToString());
        command.Parameters.AddWithValue("$recipientId", recipientId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static void AddIdentityParameters(SqliteCommand command, DeliveryIntent intent)
    {
        command.Parameters.AddWithValue("$jobId", intent.JobId.ToString());
        command.Parameters.AddWithValue("$variantId", intent.VariantId.ToString());
        command.Parameters.AddWithValue("$artifactId", intent.ArtifactId.ToString());
        command.Parameters.AddWithValue("$recipientId", intent.RecipientId);
    }
}
