using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Critique;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Validation;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.Infrastructure.QualityAssurance;

/// <summary>Анализирует render-output и публикует неизменяемый Style Similarity V2.</summary>
public sealed class StyleSimilarityCritique : IStyleSimilarityCritique
{
    private const string ThresholdsVersion = "style-similarity-thresholds.v2";
    private const string ToolVersion = "style-similarity-critic-v2";
    private const decimal PassingScore = 70m;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IReferenceStyleStructureAnalyzer analyzer;
    private readonly IArtifactStore artifactStore;
    private readonly string workspaceRoot;

    /// <summary>Создаёт evaluator Style Similarity.</summary>
    /// <param name="analyzer">Прямой Mimic analyzer без intake-persistence decorator.</param>
    /// <param name="artifactStore">Хранилище артефактов; <see langword="null" /> недопустимо.</param>
    /// <param name="workspaceRoot">Корень локального workspace.</param>
    public StyleSimilarityCritique(
        IReferenceStyleStructureAnalyzer analyzer,
        IArtifactStore artifactStore,
        string workspaceRoot)
    {
        this.analyzer = analyzer ?? throw new ArgumentNullException(nameof(analyzer));
        this.artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root cannot be empty.", nameof(workspaceRoot));
        this.workspaceRoot = Path.GetFullPath(workspaceRoot);
    }

    /// <inheritdoc />
    public async Task<StyleSimilarityCritiqueResult> EvaluateAndPublishAsync(
        StyleSimilarityCritiqueRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.StyleProfile.SchemaVersion < StyleProfile.ReferenceSchemaVersion
            || request.StyleProfile.ReferenceAnalysis is null)
            return Failed("style_similarity.profile_unsupported", "Style Similarity requires a Style Profile V3 reference analysis.");
        if (request.RenderArtifact.ArtifactType != "render-output"
            || request.RenderArtifact.ArtifactId.IsEmpty
            || string.IsNullOrWhiteSpace(request.RenderArtifact.Sha256))
            return Failed("style_similarity.render_invalid", "The render-output identity is incomplete.");

        ArtifactId reportId = CreateReportId(request);
        ArtifactRecord? existing = await artifactStore.GetAsync(reportId, cancellationToken);
        if (existing is not null)
            return await LoadExistingAsync(existing, request, cancellationToken);

        ArtifactId profileArtifactId = CreateStyleProfileArtifactId(request.StyleProfile);
        ArtifactRecord? profileArtifact = await artifactStore.GetAsync(profileArtifactId, cancellationToken);
        if (profileArtifact?.ParentArtifactId is not ArtifactId referenceArtifactId)
            return Failed("style_similarity.reference_artifact_missing", "The Style Profile reference artifact is unavailable.");
        ArtifactRecord? referenceArtifact = await artifactStore.GetAsync(referenceArtifactId, cancellationToken);
        string referenceSha256 = referenceArtifact?.Sha256
            ?? request.StyleProfile.Provenance.FirstOrDefault()?.ReferenceSha256
            ?? string.Empty;
        if (!IsSha256(referenceSha256))
            return Failed("style_similarity.reference_artifact_invalid", "The Style Profile reference SHA-256 is unavailable.");

        ReferenceStyleStructureResult analysis = await analyzer.AnalyzeAsync(
            new ReferenceStyleStructureRequest(
                request.RenderFilePath,
                ReferenceSha256: request.RenderArtifact.Sha256),
            cancellationToken);
        if (analysis is ReferenceStyleStructureResult.Failed failed)
            return Failed(failed.ErrorCode, failed.ErrorMessage);
        if (analysis is ReferenceStyleStructureResult.Cancelled cancelled)
            return new StyleSimilarityCritiqueResult.Cancelled(cancelled.ErrorCode, cancelled.ErrorMessage);
        if (analysis is ReferenceStyleStructureResult.UnknownResult unknown)
            return Failed("style_similarity.unknown_result", unknown.ErrorMessage);

        ReferenceStyleStructureResult.Succeeded succeeded = (ReferenceStyleStructureResult.Succeeded)analysis;
        if (!string.Equals(
                succeeded.Provenance.ReferenceSha256,
                request.RenderArtifact.Sha256,
                StringComparison.Ordinal))
            return Failed("style_similarity.render_hash_mismatch", "The analyzer provenance does not match the render-output SHA-256.");
        StyleSimilarityResult similarity = StyleSimilarityCalculator.Calculate(
            request.StyleProfile.ReferenceAnalysis,
            succeeded.Analysis);
        string visualVerdict = !similarity.HasSufficientCoverage ? "Inconclusive"
            : similarity.Score >= PassingScore ? "Passed" : "Failed";
        byte[] content = SerializeReport(
            request,
            referenceArtifactId,
            referenceSha256,
            succeeded.Provenance,
            similarity,
            visualVerdict);
        using (JsonDocument report = JsonDocument.Parse(content))
        {
            if (StyleSimilarityContractValidator.ValidateSemantics(report.RootElement).Count != 0)
                return Failed("style_similarity.report_invalid", "The generated Style Similarity report failed semantic validation.");
        }
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        string relativePath = Path.GetRelativePath(
            workspaceRoot,
            Path.Combine(
                Path.GetDirectoryName(request.RenderFilePath)!,
                $"style-similarity-{reportId}.json"))
            .Replace(Path.DirectorySeparatorChar, '/');
        string finalPath;
        try
        {
            finalPath = SafeFileTree.Resolve(workspaceRoot, relativePath);
        }
        catch (IOException exception)
        {
            return Failed("style_similarity.path_invalid", exception.Message);
        }

        string temporaryPath = finalPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            if (File.Exists(finalPath))
            {
                if (!await FileMatchesAsync(finalPath, content.LongLength, sha256, cancellationToken))
                    return Failed("style_similarity.artifact_conflict", "The immutable report path contains different content.");
            }
            else
            {
                await WriteTemporaryAsync(temporaryPath, content, cancellationToken);
                File.Move(temporaryPath, finalPath, overwrite: false);
            }
            string metadata = JsonSerializer.Serialize(new
            {
                schemaVersion = 2,
                styleProfileRevisionId = request.StyleProfile.RevisionId.ToString(),
                renderArtifactId = request.RenderArtifact.ArtifactId.ToString(),
                renderSha256 = request.RenderArtifact.Sha256,
                referenceArtifactId = referenceArtifactId.ToString(),
                thresholdsVersion = ThresholdsVersion,
                score = similarity.Score,
                visualQualityVerdict = visualVerdict
            }, JsonOptions);
            ArtifactRecord record = new(
                reportId,
                "style-similarity",
                relativePath,
                sha256,
                content.LongLength,
                metadata,
                request.RenderArtifact.ArtifactId,
                ToolVersion,
                request.JobId,
                request.VariantId);
            ArtifactRegistrationResult registration = await artifactStore.RegisterAsync(record, cancellationToken);
            return registration switch
            {
                ArtifactRegistrationResult.Created => new StyleSimilarityCritiqueResult.Published(
                    reportId, sha256, similarity.Score, visualVerdict),
                ArtifactRegistrationResult.Existing stored when SameRecord(stored.Record, record) =>
                    new StyleSimilarityCritiqueResult.Published(reportId, sha256, similarity.Score, visualVerdict),
                ArtifactRegistrationResult.Existing => Failed(
                    "style_similarity.artifact_conflict", "The report artifact ID has different metadata."),
                ArtifactRegistrationResult.Rejected rejected => Failed(
                    "style_similarity.artifact_register_failed", rejected.Message),
                _ => Failed("style_similarity.artifact_register_failed", "The artifact store returned an unsupported result.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new StyleSimilarityCritiqueResult.Cancelled(
                "style_similarity.cancelled", "Style Similarity was cancelled by the caller.");
        }
        catch (IOException exception)
        {
            return Failed("style_similarity.artifact_publish_failed", exception.Message);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private async Task<StyleSimilarityCritiqueResult> LoadExistingAsync(
        ArtifactRecord existing,
        StyleSimilarityCritiqueRequest request,
        CancellationToken cancellationToken)
    {
        if (existing.ParentArtifactId != request.RenderArtifact.ArtifactId
            || existing.JobId != request.JobId
            || existing.VariantId != request.VariantId
            || existing.Sha256 is null
            || existing.SizeBytes is null
            || string.IsNullOrWhiteSpace(existing.MetadataJson))
            return Failed("style_similarity.artifact_conflict", "The saved report has a different identity.");
        string path = SafeFileTree.Resolve(workspaceRoot, existing.RelativePath);
        if (!File.Exists(path) || new FileInfo(path).Length != existing.SizeBytes)
            return Failed("style_similarity.artifact_missing", "The saved report file is unavailable.");
        await using FileStream stream = File.OpenRead(path);
        string actualHash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        if (!string.Equals(actualHash, existing.Sha256, StringComparison.Ordinal))
            return Failed("style_similarity.artifact_conflict", "The saved report SHA-256 does not match its record.");
        try
        {
            using JsonDocument metadata = JsonDocument.Parse(existing.MetadataJson);
            decimal score = metadata.RootElement.GetProperty("score").GetDecimal();
            string verdict = metadata.RootElement.GetProperty("visualQualityVerdict").GetString()!;
            return new StyleSimilarityCritiqueResult.Published(existing.ArtifactId, existing.Sha256, score, verdict);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Failed("style_similarity.artifact_conflict", "The saved report metadata is invalid.");
        }
    }

    private static byte[] SerializeReport(
        StyleSimilarityCritiqueRequest request,
        ArtifactId referenceArtifactId,
        string referenceSha256,
        ReferenceStyleStructureProvenance provenance,
        StyleSimilarityResult result,
        string visualVerdict) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            referenceArtifact = new { id = referenceArtifactId.ToString(), sha256 = referenceSha256 },
            renderedArtifact = new { id = request.RenderArtifact.ArtifactId.ToString(), sha256 = request.RenderArtifact.Sha256 },
            styleProfile = new
            {
                id = request.StyleProfile.Id.ToString(),
                revisionId = request.StyleProfile.RevisionId.ToString(),
                fingerprint = request.StyleProfile.Fingerprint
            },
            analyzer = new
            {
                version = provenance.AnalyzerVersion,
                commitSha = provenance.CommitSha,
                toolSchemaSha256 = provenance.ToolSchemaSha256
            },
            thresholdsVersion = ThresholdsVersion,
            score = result.Score,
            coverageFraction = result.CoverageFraction,
            visualQuality = new { verdict = visualVerdict },
            metrics = new
            {
                cutTiming = result.CutTiming.Status == StyleSimilarityMetricStatus.Measured
                    ? (object)new
                    {
                        status = "Measured",
                        result.CutTiming.ScoreFraction,
                        measurement = new
                        {
                            result.CutTiming.NormalizedMeanAbsoluteError,
                            result.CutTiming.MeanAbsoluteErrorSeconds,
                            result.CutTiming.ComparedBoundaryCount,
                            result.CutTiming.UnmatchedShotCount
                        }
                    }
                    : Skipped(result.CutTiming.SkipReason),
                shotDuration = new
                {
                    status = "Measured",
                    result.ShotDuration.ScoreFraction,
                    measurement = new
                    {
                        result.ShotDuration.MeanRelativeError,
                        result.ShotDuration.ComparedShotCount,
                        result.ShotDuration.UnmatchedShotCount
                    }
                },
                hardCutBoundaries = result.HardCutBoundaries.Status == StyleSimilarityMetricStatus.Measured
                    ? Match(result.HardCutBoundaries)
                    : Skipped(result.HardCutBoundaries.SkipReason),
                transitions = Skipped(result.Transitions.SkipReason),
                motion = result.Motion.Status == StyleSimilarityMetricStatus.Measured
                    ? Match(result.Motion)
                    : Skipped(result.Motion.SkipReason),
                captions = result.Captions.Status == StyleSimilarityMetricStatus.Measured
                    ? (object)new
                    {
                        status = "Measured",
                        result.Captions.ScoreFraction,
                        measurement = new
                        {
                            meanBoundingBoxIntersectionOverUnion = result.Captions.MeanBoundingBoxIntersectionOverUnion,
                            result.Captions.ComparedCaptionCount
                        }
                    }
                    : Skipped(result.Captions.SkipReason),
                bpm = result.BeatsPerMinute.Status == StyleSimilarityMetricStatus.Measured
                    ? (object)new
                    {
                        status = "Measured",
                        result.BeatsPerMinute.ScoreFraction,
                        measurement = new { absoluteErrorBeatsPerMinute = result.BeatsPerMinute.AbsoluteError }
                    }
                    : Skipped(result.BeatsPerMinute.SkipReason)
            }
        }, JsonOptions);

    private static object Match(StyleSimilarityMatchMetric metric) => new
    {
        status = "Measured",
        metric.ScoreFraction,
        measurement = new { metric.MatchFraction, metric.MatchedCount, metric.ComparedCount }
    };

    private static object Skipped(StyleSimilaritySkipReason? reason) => new
    {
        status = "Skipped",
        reason = reason?.ToString() ?? StyleSimilaritySkipReason.InsufficientComparableData.ToString()
    };

    private static async Task WriteTemporaryAsync(string path, byte[] content, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync(content, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static async Task<bool> FileMatchesAsync(
        string path,
        long expectedSize,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        if (new FileInfo(path).Length != expectedSize) return false;
        await using FileStream stream = File.OpenRead(path);
        string actualSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        return string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal);
    }

    private static ArtifactId CreateReportId(StyleSimilarityCritiqueRequest request)
    {
        byte[] identity = Encoding.UTF8.GetBytes(
            $"style-similarity-v1:{request.JobId}:{request.VariantId}:{request.RenderArtifact.ArtifactId}:{request.RenderArtifact.Sha256}:{request.StyleProfile.RevisionId}:{request.StyleProfile.Fingerprint}:{ThresholdsVersion}");
        return new ArtifactId(new Guid(SHA256.HashData(identity).AsSpan(0, 16)));
    }

    private static ArtifactId CreateStyleProfileArtifactId(StyleProfile profile)
    {
        byte[] identity = Encoding.UTF8.GetBytes($"style-profile:{profile.Id}:{profile.RevisionId}");
        return new ArtifactId(new Guid(SHA256.HashData(identity).AsSpan(0, 16)));
    }

    private static bool SameRecord(ArtifactRecord left, ArtifactRecord right) =>
        left.ArtifactId == right.ArtifactId
        && left.ParentArtifactId == right.ParentArtifactId
        && left.Sha256 == right.Sha256
        && left.SizeBytes == right.SizeBytes
        && left.RelativePath == right.RelativePath;

    private static bool IsSha256(string value) =>
        value.Length == 64
        && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static StyleSimilarityCritiqueResult.Failed Failed(string code, string message) => new(code, message);
}
