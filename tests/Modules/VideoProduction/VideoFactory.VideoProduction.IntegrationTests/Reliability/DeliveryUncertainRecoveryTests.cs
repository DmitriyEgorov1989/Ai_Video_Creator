using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Infrastructure.Delivery;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Reliability;

public sealed class DeliveryUncertainRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UncertainSendRecoversWithoutSecondSend(bool lostResponse)
    {
        string root = Path.Combine(Path.GetTempPath(), $"delivery-uncertain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "final"));
        string connectionString = $"Data Source={Path.Combine(root, "jobs.sqlite")};Pooling=False";
        try
        {
            await new SqliteMigrationRunner(connectionString).InitializeAsync(CancellationToken.None);
            JobId jobId = JobId.New();
            VariantId variantId = VariantId.New();
            byte[] finalBytes = [1, 2, 3];
            string finalHash = Convert.ToHexStringLower(SHA256.HashData(finalBytes));
            await File.WriteAllBytesAsync(Path.Combine(root, "final", "video.mp4"), finalBytes);
            ArtifactRecord render = Artifact("render-output", "render.mp4", new string('b', 64), 4);
            ArtifactRecord qa = Artifact("qa-report", "qa.json", new string('c', 64), 5, render.ArtifactId);
            ArtifactRecord final = Artifact("final-mp4", "final/video.mp4", finalHash, finalBytes.Length, render.ArtifactId);
            string manifestJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                jobId,
                variantId,
                render = new { artifactId = render.ArtifactId, sha256 = render.Sha256, sizeBytes = render.SizeBytes },
                qa = new { artifactId = qa.ArtifactId, sha256 = qa.Sha256, sizeBytes = qa.SizeBytes },
                final = new { artifactId = final.ArtifactId, sha256 = final.Sha256, sizeBytes = final.SizeBytes },
                finalArtifactId = final.ArtifactId,
                qaArtifactId = qa.ArtifactId
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            byte[] manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifestJson);
            await File.WriteAllBytesAsync(Path.Combine(root, "final", "manifest.json"), manifestBytes);
            ArtifactRecord manifest = Artifact(
                "manifest", "final/manifest.json", Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),
                manifestBytes.Length, final.ArtifactId);
            await SeedIdentityAsync(connectionString, jobId, variantId, final);

            IArtifactStore artifacts = new ArtifactSet([render, qa, final, manifest]);
            RecordingDelivery transport = new(finalHash, finalBytes.Length, lostResponse);
            SqliteDeliveryReceiptStore receipts = new(connectionString);
            DeliveryStageExecutor interrupted = new(
                artifacts, transport, lostResponse ? receipts : new CrashOnCompleteStore(receipts), root, 123456);
            JobCreationRecord job = new(
                jobId,
                variantId,
                new JobRequest(ArtifactId.New(), "comment", ProductionMode.Fast, new ProductionSettings(null, true, false)),
                JobProgress.Restore(JobStatus.Running, ProductionStage.Delivery, ProductionMode.Fast, ProductionMode.Fast, null),
                null);

            if (lostResponse)
            {
                StageExecutionResult first = await interrupted.ExecuteAsync(job, CancellationToken.None);
                Assert.Equal(StageExecutionKind.Permanent, first.Kind);
                Assert.Equal("delivery.unknown_result", first.ErrorCode);
                Assert.True(await receipts.HasUncertainAsync(jobId, variantId, final.ArtifactId, 123456, CancellationToken.None));
            }
            else
                await Assert.ThrowsAsync<SimulatedCrashException>(
                    () => interrupted.ExecuteAsync(job, CancellationToken.None));
            DeliveryStageExecutor recovered = new(artifacts, transport, new SqliteDeliveryReceiptStore(connectionString), root, 123456);

            StageExecutionResult result = await recovered.ExecuteAsync(job, CancellationToken.None);

            Assert.Equal(StageExecutionKind.Permanent, result.Kind);
            Assert.Equal("delivery.unknown_result", result.ErrorCode);
            Assert.StartsWith("DeliveryUncertain:", result.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal(1, transport.Calls);

            ArtifactRecord Artifact(string type, string path, string hash, long size, ArtifactId? parent = null) =>
                new(ArtifactId.New(), type, path, hash, size, null, parent, "test", jobId, variantId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private static async Task SeedIdentityAsync(
        string connectionString,
        JobId jobId,
        VariantId variantId,
        ArtifactRecord final)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO jobs (
                job_id, source_artifact_id, comment, requested_mode, captions_enabled, music_enabled,
                status, stage, created_at, updated_at, active_variant_id)
            VALUES ($jobId, $sourceId, 'test', 0, 0, 0, 1, 8, $now, $now, $variantId);
            INSERT INTO variants (variant_id, job_id, created_at, updated_at)
            VALUES ($variantId, $jobId, $now, $now);
            INSERT INTO artifacts (
                artifact_id, job_id, variant_id, artifact_type, relative_path, sha256,
                size_bytes, created_at)
            VALUES ($artifactId, $jobId, $variantId, 'final-mp4', $path, $hash, $size, $now);
            """;
        command.Parameters.AddWithValue("$jobId", jobId.ToString());
        command.Parameters.AddWithValue("$sourceId", ArtifactId.New().ToString());
        command.Parameters.AddWithValue("$variantId", variantId.ToString());
        command.Parameters.AddWithValue("$artifactId", final.ArtifactId.ToString());
        command.Parameters.AddWithValue("$path", final.RelativePath);
        command.Parameters.AddWithValue("$hash", final.Sha256);
        command.Parameters.AddWithValue("$size", final.SizeBytes);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
    }

    private sealed class CrashOnCompleteStore(IDeliveryReceiptStore inner) : IDeliveryReceiptStore
    {
        public Task<DeliveryIntentStart> TryStartAsync(DeliveryIntent intent, CancellationToken cancellationToken) =>
            inner.TryStartAsync(intent, cancellationToken);

        public Task<DeliveryIntentStart> TryStartRepeatAsync(DeliveryIntent intent, CancellationToken cancellationToken) =>
            inner.TryStartRepeatAsync(intent, cancellationToken);

        public Task CompleteAsync(DeliveryReceipt receipt, CancellationToken cancellationToken) =>
            throw new SimulatedCrashException();

        public Task<DeliveryReconciliationResult> ReconcileAsync(
            DeliveryReconciliation reconciliation,
            CancellationToken cancellationToken) => inner.ReconcileAsync(reconciliation, cancellationToken);

        public Task AppendAsync(DeliveryReceipt receipt, CancellationToken cancellationToken) =>
            inner.AppendAsync(receipt, cancellationToken);

        public Task<bool> HasSucceededAsync(
            JobId jobId,
            VariantId variantId,
            ArtifactId artifactId,
            long recipientId,
            CancellationToken cancellationToken) =>
            inner.HasSucceededAsync(jobId, variantId, artifactId, recipientId, cancellationToken);

        public Task<bool> HasUncertainAsync(
            JobId jobId, VariantId variantId, ArtifactId artifactId, long recipientId,
            CancellationToken cancellationToken) =>
            inner.HasUncertainAsync(jobId, variantId, artifactId, recipientId, cancellationToken);
    }

    private sealed class RecordingDelivery(string hash, long size, bool lostResponse) : IVideoDelivery
    {
        public int Calls { get; private set; }

        public Task<VideoDeliveryResult> SendAsync(VideoDeliveryRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(lostResponse ? VideoDeliveryResult.Unknown("lost response")
                : VideoDeliveryResult.Succeeded("message-1", hash, size));
        }
    }

    private sealed class ArtifactSet(IReadOnlyList<ArtifactRecord> records) : IArtifactStore
    {
        public Task<ArtifactRecord?> GetAsync(ArtifactId artifactId, CancellationToken cancellationToken) =>
            Task.FromResult(records.SingleOrDefault(record => record.ArtifactId == artifactId));

        public Task<ArtifactRecord?> FindLatestAsync(JobId jobId, string artifactType, CancellationToken cancellationToken) =>
            Task.FromResult(records.LastOrDefault(record => record.JobId == jobId && record.ArtifactType == artifactType));

        public Task<IReadOnlyList<ArtifactRecord>> ListAsync(JobId jobId, string artifactType, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ArtifactRecord>>(
                records.Where(record => record.JobId == jobId && record.ArtifactType == artifactType).ToArray());

        public Task<ArtifactRegistrationResult> RegisterAsync(ArtifactRecord record, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class SimulatedCrashException : Exception;
}
