using System.Security.Cryptography;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Загружает зарегистрированный эталон и опубликованные кадры из локального workspace.</summary>
public sealed class StyleProfileReferenceSource : IStyleProfileReferenceSource
{
    private readonly IStyleProfileStore styleProfileStore;
    private readonly IArtifactStore artifactStore;
    private readonly string workspaceRoot;
    private readonly decimal costLimitUsd;
    private readonly decimal confidenceThresholdFraction;

    /// <summary>Создаёт безопасный файловый источник эталона профиля.</summary>
    /// <param name="styleProfileStore">Хранилище intake-сессий; <see langword="null" /> недопустимо.</param>
    /// <param name="artifactStore">Хранилище описаний артефактов; <see langword="null" /> недопустимо.</param>
    /// <param name="workspaceRoot">Существующий корень workspace; пустое значение недопустимо.</param>
    /// <param name="costLimitUsd">Неотрицательный лимит облачного анализа в долларах США.</param>
    /// <param name="confidenceThresholdFraction">Порог уверенности от <c>0</c> до <c>1</c>.</param>
    public StyleProfileReferenceSource(
        IStyleProfileStore styleProfileStore,
        IArtifactStore artifactStore,
        string workspaceRoot,
        decimal costLimitUsd,
        decimal confidenceThresholdFraction)
    {
        this.styleProfileStore = styleProfileStore ?? throw new ArgumentNullException(nameof(styleProfileStore));
        this.artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root cannot be empty.", nameof(workspaceRoot));
        if (costLimitUsd < 0m)
            throw new ArgumentOutOfRangeException(nameof(costLimitUsd));
        if (confidenceThresholdFraction is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(confidenceThresholdFraction));

        this.workspaceRoot = Path.GetFullPath(workspaceRoot);
        this.costLimitUsd = costLimitUsd;
        this.confidenceThresholdFraction = confidenceThresholdFraction;
    }

    /// <inheritdoc />
    public async Task<StyleProfileReferenceSourceResult> LoadAsync(
        Guid sessionId,
        long telegramUserId,
        CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty || telegramUserId <= 0)
            return Failure("style_profile.reference_invalid", "Session and user identifiers must be valid.");

        try
        {
            StyleProfileIntakeSession? intake = await styleProfileStore.GetOpenIntakeAsync(
                telegramUserId, cancellationToken);
            if (intake is null || intake.SessionId != sessionId)
                return Failure("style_profile.intake_not_found", "The style profile intake session was not found.");
            if (intake.Status != StyleProfileIntakeStatus.Analyzing || intake.ReferenceArtifactId is null)
                return Failure("style_profile.intake_conflict", "The style profile intake session is not analyzing a reference.");

            ArtifactRecord? artifact = await artifactStore.GetAsync(
                intake.ReferenceArtifactId.Value, cancellationToken);
            if (artifact is null)
                return Failure("style_profile.reference_not_found", "The reference artifact was not found.");
            if (artifact.ArtifactType is not ("StyleProfileReferenceVideo" or "style-profile-reference"))
                return Failure("style_profile.reference_type_invalid", "The artifact is not a style profile reference video.");
            if (!IsSha256(artifact.Sha256) || artifact.SizeBytes is null or < 0)
                return Failure("style_profile.reference_unverified", "The reference artifact has no verified hash and size.");

            string referencePath;
            try
            {
                referencePath = Storage.SafeFileTree.Resolve(workspaceRoot, artifact.RelativePath);
            }
            catch (IOException)
            {
                return Failure("style_profile.reference_path_invalid", "The reference artifact path is outside the workspace.");
            }

            if (!File.Exists(referencePath))
                return Failure("style_profile.reference_not_found", "The reference artifact file was not found.");
            FileInfo file = new(referencePath);
            if (file.Length != artifact.SizeBytes.Value)
                return Failure("style_profile.reference_size_mismatch", "The reference artifact size does not match its record.");
            string actualSha256 = await ComputeHashAsync(referencePath, cancellationToken);
            if (!string.Equals(actualSha256, artifact.Sha256, StringComparison.Ordinal))
                return Failure("style_profile.reference_hash_mismatch", "The reference artifact hash does not match its record.");

            string frameDirectory = $"style-profiles/intake/{sessionId:N}/frames";
            StoredStyleProfileRevision? basis = intake.BaseRevisionId is { } baseRevision
                ? await styleProfileStore.GetRevisionAsync(telegramUserId, baseRevision, cancellationToken) : null;
            if (intake.BaseRevisionId is not null && (basis is null || basis.ReferenceArtifactId != artifact.ArtifactId))
                return Failure("style_profile.revision_mismatch", "The base revision does not match the owned reference.");
            return new StyleProfileReferenceSourceResult.Loaded(new StyleProfileReference(
                artifact.ArtifactId,
                new StyleReferenceAnalysisRequest(
                    referencePath,
                    actualSha256,
                    workspaceRoot,
                    frameDirectory, VisualFramesOnly: basis is not null),
                costLimitUsd,
                confidenceThresholdFraction) { BaseProfile = basis?.Profile });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new StyleProfileReferenceSourceResult.Cancelled(
                "style_profile.reference_cancelled",
                "The reference loading was cancelled by the caller.");
        }
    }

    /// <inheritdoc />
    public async Task<StyleProfileFrameSourceResult> LoadFramesAsync(
        Guid sessionId,
        IReadOnlyList<StyleReferenceFrame> frames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (sessionId == Guid.Empty)
            return FrameFailure("style_profile.frames_invalid", "Session ID cannot be empty.");

        string frameRoot;
        try
        {
            frameRoot = Storage.SafeFileTree.Resolve(
                workspaceRoot, $"style-profiles/intake/{sessionId:N}/frames");
        }
        catch (IOException)
        {
            return FrameFailure("style_profile.frame_path_invalid", "The frame directory is outside the workspace.");
        }

        List<StyleVisionFrame> loaded = new(frames.Count);
        foreach (StyleReferenceFrame frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string framePath;
            try
            {
                framePath = Storage.SafeFileTree.Resolve(frameRoot, frame.RelativePath);
            }
            catch (IOException)
            {
                return FrameFailure("style_profile.frame_path_invalid", "A frame path is outside its published directory.");
            }

            if (!File.Exists(framePath))
                return FrameFailure("style_profile.frame_not_found", "A published frame file was not found.");
            byte[] bytes = await File.ReadAllBytesAsync(framePath, cancellationToken);
            string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!IsSha256(frame.Sha256)
                || !string.Equals(actualSha256, frame.Sha256, StringComparison.Ordinal))
                return FrameFailure("style_profile.frame_hash_mismatch", "A published frame hash does not match its description.");

            loaded.Add(new StyleVisionFrame(
                bytes,
                frame.TimestampMicroseconds,
                frame.WidthPixels,
                frame.HeightPixels,
                actualSha256,
                frame.Purpose));
        }

        return new StyleProfileFrameSourceResult.Loaded(loaded);
    }

    private static StyleProfileReferenceSourceResult.Failed Failure(string code, string message) => new(code, message);

    private static StyleProfileFrameSourceResult.Failed FrameFailure(string code, string message) => new(code, message);

    private static bool IsSha256(string? value) =>
        value is { Length: 64 }
        && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static async Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }
}
