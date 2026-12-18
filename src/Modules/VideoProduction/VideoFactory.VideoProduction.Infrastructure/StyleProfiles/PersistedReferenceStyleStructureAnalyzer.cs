using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Переиспользует проверенный immutable artifact структурного анализа до повторного вызова Mimic.</summary>
public sealed class PersistedReferenceStyleStructureAnalyzer : IReferenceStyleStructureAnalyzer, IDisposable
{
    private const string ArtifactType = "style-profile-mimic-analysis";
    private const string ToolVersion = "style-profile-mimic-analysis-v1";
    private const string ContractVersion = "reference-style-structure-v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly IReferenceStyleStructureAnalyzer inner;
    private readonly IArtifactStore artifactStore;
    private readonly string workspaceRoot;
    private readonly IMimicAnalysisOperationStore? operationStore;

    /// <summary>Создаёт persisted decorator структурного анализатора.</summary>
    /// <param name="inner">Mimic analyzer; <see langword="null" /> недопустим.</param>
    /// <param name="artifactStore">Хранилище immutable artifacts; <see langword="null" /> недопустимо.</param>
    /// <param name="workspaceRoot">Существующий доверенный корень workspace; пустое значение недопустимо.</param>
    public PersistedReferenceStyleStructureAnalyzer(
        IReferenceStyleStructureAnalyzer inner,
        IArtifactStore artifactStore,
        string workspaceRoot)
        : this(inner, artifactStore, operationStore: null, workspaceRoot)
    {
    }

    /// <summary>Создаёт persisted decorator с устойчивым барьером повторного вызова Mimic.</summary>
    /// <param name="inner">Mimic analyzer; <see langword="null" /> недопустим.</param>
    /// <param name="artifactStore">Хранилище immutable artifacts; <see langword="null" /> недопустимо.</param>
    /// <param name="operationStore">Устойчивое хранилище intent/result или <see langword="null" /> только для legacy-вызова без recovery barrier.</param>
    /// <param name="workspaceRoot">Существующий доверенный корень workspace; пустое значение недопустимо.</param>
    public PersistedReferenceStyleStructureAnalyzer(
        IReferenceStyleStructureAnalyzer inner,
        IArtifactStore artifactStore,
        IMimicAnalysisOperationStore? operationStore,
        string workspaceRoot)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        this.artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        this.operationStore = operationStore;
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root cannot be empty.", nameof(workspaceRoot));
        this.workspaceRoot = Path.GetFullPath(workspaceRoot);
    }

    /// <inheritdoc />
    public async Task<ReferenceStyleStructureResult> AnalyzeAsync(
        ReferenceStyleStructureRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool hasSession = request.SessionId != Guid.Empty;
        bool hasReferenceArtifact = !request.ReferenceArtifactId.IsEmpty;
        bool hasArtifactContext = hasSession && hasReferenceArtifact;
        bool hasPartialArtifactContext = hasSession != hasReferenceArtifact;
        if (hasPartialArtifactContext || !IsSha256(request.ReferenceSha256))
        {
            return Failure(
                "analysis.mimic_artifact_context_invalid",
                "Persisted Mimic analysis requires SHA-256 and either both session and reference artifact or neither.");
        }

        ArtifactId artifactId = hasArtifactContext ? CreateArtifactId(request) : default;
        string? relativePath = hasArtifactContext
            ? $"style-profiles/intake/{request.SessionId:N}/mimic-analysis.json"
            : null;
        string? finalPath = null;
        try
        {
            if (hasArtifactContext)
            {
                finalPath = Storage.SafeFileTree.Resolve(workspaceRoot, relativePath!);
                ArtifactRecord? existing = await artifactStore.GetAsync(artifactId, cancellationToken);
                if (existing is not null)
                    return await LoadExistingAsync(existing, request, finalPath, relativePath!, cancellationToken);
            }

            string operationKey = MimicAnalysisOperationKey.Create(
                request.ReferenceSha256!,
                MimicMcpReferenceStyleStructureAnalyzer.ExpectedServerVersion,
                ContractVersion,
                MimicMcpReferenceStyleStructureAnalyzer.ExpectedSchemaSha256);
            if (operationStore is not null)
            {
                MimicAnalysisOperationIntent intent = new(
                    operationKey,
                    request.ReferenceSha256!,
                    MimicMcpReferenceStyleStructureAnalyzer.ExpectedServerVersion,
                    ContractVersion,
                    MimicMcpReferenceStyleStructureAnalyzer.ExpectedSchemaSha256);
                BeginMimicAnalysisOperationResult begin = await operationStore.BeginAsync(intent, cancellationToken);
                if (begin is BeginMimicAnalysisOperationResult.Existing existingOperation)
                {
                    if (existingOperation.Operation.Status == MimicAnalysisOperationStatus.Succeeded
                        && existingOperation.Operation.Result is not null)
                    {
                        if (!MatchesPinnedOperationResult(
                                existingOperation.Operation.Result, request.ReferenceSha256!))
                            return Failure(
                                "analysis.mimic_operation_invalid",
                                "Persisted Mimic operation result failed pinned provenance validation.");
                        return hasArtifactContext
                            ? await PublishAsync(
                                artifactId, relativePath!, finalPath!, request,
                                existingOperation.Operation.Result, cancellationToken)
                            : existingOperation.Operation.Result;
                    }
                    return new ReferenceStyleStructureResult.UnknownResult(
                        "analysis.mimic_unknown_result",
                        "A previous Mimic call may have completed, so it will not be repeated automatically.");
                }
            }

            ReferenceStyleStructureResult analyzed = await inner.AnalyzeAsync(request, cancellationToken);
            if (analyzed is not ReferenceStyleStructureResult.Succeeded succeeded)
            {
                if (operationStore is not null
                    && analyzed is ReferenceStyleStructureResult.Failed or ReferenceStyleStructureResult.Cancelled)
                {
                    using CancellationTokenSource persistenceCts = new(TimeSpan.FromSeconds(5));
                    await operationStore.AbandonAsync(operationKey, persistenceCts.Token);
                }
                return analyzed;
            }
            if (!string.Equals(succeeded.Provenance.ReferenceSha256, request.ReferenceSha256, StringComparison.Ordinal))
                return Failure("analysis.mimic_reference_hash_mismatch", "Mimic analyzed bytes that do not match the verified reference.");
            if (!MimicMcpReferenceStyleStructureAnalyzer.IsPinnedProvenance(succeeded.Provenance))
                return Failure("analysis.mimic_artifact_version_mismatch", "Mimic analysis provenance does not match the pinned runtime.");

            if (operationStore is not null)
            {
                using CancellationTokenSource persistenceCts = new(TimeSpan.FromSeconds(5));
                await operationStore.CompleteAsync(operationKey, succeeded, persistenceCts.Token);
            }

            return hasArtifactContext
                ? await PublishAsync(
                    artifactId, relativePath!, finalPath!, request, succeeded, cancellationToken)
                : succeeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ReferenceStyleStructureResult.Cancelled(
                "analysis.cancelled", "Persisted Mimic analysis was cancelled.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Failure("analysis.mimic_artifact_invalid", exception.Message);
        }
    }

    private async Task<ReferenceStyleStructureResult> PublishAsync(
        ArtifactId artifactId,
        string relativePath,
        string finalPath,
        ReferenceStyleStructureRequest request,
        ReferenceStyleStructureResult.Succeeded succeeded,
        CancellationToken cancellationToken)
    {
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(succeeded, JsonOptions);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        string directory = Path.GetDirectoryName(finalPath)
            ?? throw new IOException("Mimic analysis artifact directory cannot be resolved.");
        string temporaryPath = Path.Combine(directory, $".mimic-analysis.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(finalPath))
            {
                await using (FileStream stream = new(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await stream.WriteAsync(content, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            else if (!await HasContentAsync(finalPath, content.LongLength, sha256, cancellationToken))
            {
                return Failure("analysis.mimic_artifact_conflict", "Mimic analysis path contains different content.");
            }

            ArtifactRecord record = new(
                artifactId,
                ArtifactType,
                relativePath,
                sha256,
                content.LongLength,
                JsonSerializer.Serialize(new
                {
                    sessionId = request.SessionId.ToString("N"),
                    analyzerVersion = succeeded.Provenance.AnalyzerVersion,
                    commitSha = succeeded.Provenance.CommitSha,
                    toolSchemaSha256 = succeeded.Provenance.ToolSchemaSha256,
                    referenceSha256 = succeeded.Provenance.ReferenceSha256
                }, JsonOptions),
                request.ReferenceArtifactId,
                ToolVersion);
            ArtifactRegistrationResult registration = await artifactStore.RegisterAsync(record, cancellationToken);
            return registration switch
            {
                ArtifactRegistrationResult.Created => succeeded,
                ArtifactRegistrationResult.Existing existing when SameRecord(existing.Record, record) => succeeded,
                ArtifactRegistrationResult.Existing => Failure(
                    "analysis.mimic_artifact_conflict", "Mimic analysis artifact ID has different metadata."),
                ArtifactRegistrationResult.Rejected rejected => Failure(
                    "analysis.mimic_artifact_register_failed", rejected.Message),
                _ => Failure("analysis.mimic_artifact_register_failed", "Artifact store returned an unsupported result.")
            };
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private async Task<ReferenceStyleStructureResult> LoadExistingAsync(
        ArtifactRecord record,
        ReferenceStyleStructureRequest request,
        string finalPath,
        string relativePath,
        CancellationToken cancellationToken)
    {
        if (record.ArtifactType != ArtifactType
            || record.RelativePath != relativePath
            || record.ParentArtifactId != request.ReferenceArtifactId
            || record.ToolVersion != ToolVersion
            || record.SizeBytes is null
            || !IsSha256(record.Sha256)
            || !File.Exists(finalPath)
            || !await HasContentAsync(finalPath, record.SizeBytes.Value, record.Sha256!, cancellationToken))
        {
            return Failure("analysis.mimic_artifact_invalid", "Persisted Mimic analysis artifact failed integrity validation.");
        }

        byte[] content = await File.ReadAllBytesAsync(finalPath, cancellationToken);
        ReferenceStyleStructureResult.Succeeded? succeeded =
            JsonSerializer.Deserialize<ReferenceStyleStructureResult.Succeeded>(content, JsonOptions);
        if (succeeded?.Analysis is null
            || succeeded.Provenance is null
            || !string.Equals(succeeded.Provenance.ReferenceSha256, request.ReferenceSha256, StringComparison.Ordinal)
            || !MimicMcpReferenceStyleStructureAnalyzer.IsPinnedProvenance(succeeded.Provenance)
            || !HasExpectedMetadata(record.MetadataJson, request, succeeded.Provenance))
        {
            return Failure("analysis.mimic_artifact_invalid", "Persisted Mimic analysis does not match the verified reference.");
        }
        return succeeded;
    }

    private static bool HasExpectedMetadata(
        string? metadataJson,
        ReferenceStyleStructureRequest request,
        ReferenceStyleStructureProvenance provenance)
    {
        if (string.IsNullOrWhiteSpace(metadataJson)) return false;
        using JsonDocument document = JsonDocument.Parse(metadataJson);
        JsonElement root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object
            && HasString(root, "sessionId", request.SessionId.ToString("N"))
            && HasString(root, "analyzerVersion", provenance.AnalyzerVersion)
            && HasString(root, "commitSha", provenance.CommitSha)
            && HasString(root, "toolSchemaSha256", provenance.ToolSchemaSha256)
            && HasString(root, "referenceSha256", provenance.ReferenceSha256);
    }

    private static bool HasString(JsonElement parent, string propertyName, string expected) =>
        parent.TryGetProperty(propertyName, out JsonElement property)
        && property.ValueKind == JsonValueKind.String
        && string.Equals(property.GetString(), expected, StringComparison.Ordinal);

    private static async Task<bool> HasContentAsync(
        string path,
        long expectedSize,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        FileInfo file = new(path);
        if (file.Length != expectedSize) return false;
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string actualSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        return string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal);
    }

    private static ArtifactId CreateArtifactId(ReferenceStyleStructureRequest request)
    {
        byte[] identity = Encoding.UTF8.GetBytes(
            $"mimic-analysis-v1:{request.SessionId:N}:{request.ReferenceArtifactId}:{request.ReferenceSha256}");
        return new ArtifactId(new Guid(SHA256.HashData(identity).AsSpan(0, 16)));
    }

    private static bool SameRecord(ArtifactRecord existing, ArtifactRecord requested) =>
        existing.ArtifactId == requested.ArtifactId
        && existing.ArtifactType == requested.ArtifactType
        && existing.RelativePath == requested.RelativePath
        && existing.Sha256 == requested.Sha256
        && existing.SizeBytes == requested.SizeBytes
        && existing.ParentArtifactId == requested.ParentArtifactId
        && existing.ToolVersion == requested.ToolVersion;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 }
        && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static bool MatchesPinnedOperationResult(
        ReferenceStyleStructureResult.Succeeded result,
        string referenceSha256) =>
        result.Analysis is not null
        && result.Provenance is not null
        && string.Equals(result.Provenance.ReferenceSha256, referenceSha256, StringComparison.Ordinal)
        && MimicMcpReferenceStyleStructureAnalyzer.IsPinnedProvenance(result.Provenance);

    private static ReferenceStyleStructureResult.Failed Failure(string code, string message) => new(code, message);

    /// <summary>Освобождает ресурсы вложенного adapter, если он поддерживает освобождение.</summary>
    public void Dispose()
    {
        if (inner is IDisposable disposable) disposable.Dispose();
    }
}
