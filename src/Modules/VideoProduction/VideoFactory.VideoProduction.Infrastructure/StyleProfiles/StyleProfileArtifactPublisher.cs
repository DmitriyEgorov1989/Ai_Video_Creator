using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Атомарно публикует JSON неизменяемой ревизии профиля в локальном workspace.</summary>
public sealed class StyleProfileArtifactPublisher : IStyleProfileArtifactPublisher
{
    private const string DefaultToolVersion = "style-profile-publisher-v1";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly IArtifactStore artifactStore;
    private readonly string workspaceRoot;
    private readonly string toolVersion;

    /// <summary>Создаёт publisher артефактов профиля.</summary>
    /// <param name="artifactStore">Хранилище описаний артефактов; <see langword="null" /> недопустимо.</param>
    /// <param name="workspaceRoot">Корень workspace; пустое значение недопустимо.</param>
    /// <param name="toolVersion">Непустая версия publisher, сохраняемая в артефакте; по умолчанию используется версия V1.</param>
    public StyleProfileArtifactPublisher(
        IArtifactStore artifactStore,
        string workspaceRoot,
        string toolVersion = DefaultToolVersion)
    {
        this.artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            throw new ArgumentException("Workspace root cannot be empty.", nameof(workspaceRoot));
        if (string.IsNullOrWhiteSpace(toolVersion))
            throw new ArgumentException("Tool version cannot be empty.", nameof(toolVersion));

        this.workspaceRoot = Path.GetFullPath(workspaceRoot);
        this.toolVersion = toolVersion;
    }

    /// <inheritdoc />
    public async Task<StyleProfileArtifactPublicationResult> PublishAsync(
        Guid sessionId,
        long telegramUserId,
        StyleProfile profile,
        ArtifactId referenceArtifactId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (sessionId == Guid.Empty || telegramUserId <= 0 || referenceArtifactId.IsEmpty)
            return Failure("style_profile.publish_invalid", "Publication identifiers must be valid.");

        string relativePath =
            $"style-profiles/profiles/{profile.Id}/revisions/{profile.RevisionId}.json";
        string finalPath;
        try
        {
            finalPath = Storage.SafeFileTree.Resolve(workspaceRoot, relativePath);
        }
        catch (IOException exception)
        {
            return Failure("style_profile.publish_path_invalid", exception.Message);
        }

        string? directory = Path.GetDirectoryName(finalPath);
        if (directory is null)
            return Failure("style_profile.publish_path_invalid", "The profile artifact directory cannot be resolved.");

        byte[] content = JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        ArtifactId artifactId = CreateArtifactId(profile);
        string temporaryPath = Path.Combine(
            directory, $".{Path.GetFileName(finalPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(finalPath))
            {
                await WriteTemporaryAsync(temporaryPath, content, cancellationToken);
                try
                {
                    File.Move(temporaryPath, finalPath, overwrite: false);
                }
                catch (IOException) when (File.Exists(finalPath))
                {
                    StyleProfileArtifactPublicationResult? conflict = await VerifyExistingAsync(
                        finalPath, content.LongLength, sha256, cancellationToken);
                    if (conflict is not null)
                        return conflict;
                }
            }
            else
            {
                StyleProfileArtifactPublicationResult? conflict = await VerifyExistingAsync(
                    finalPath, content.LongLength, sha256, cancellationToken);
                if (conflict is not null)
                    return conflict;
            }

            ArtifactRecord record = new(
                artifactId,
                "style-profile",
                relativePath,
                sha256,
                content.LongLength,
                JsonSerializer.Serialize(new
                {
                    schemaVersion = profile.SchemaVersion,
                    sessionId = sessionId.ToString("N"),
                    telegramUserId,
                    profileId = profile.Id.ToString(),
                    revisionId = profile.RevisionId.ToString(),
                    profile.Fingerprint,
                    profile.Provenance
                }, JsonOptions),
                referenceArtifactId,
                toolVersion);
            ArtifactRegistrationResult registration = await artifactStore.RegisterAsync(record, cancellationToken);
            return registration switch
            {
                ArtifactRegistrationResult.Created => new StyleProfileArtifactPublicationResult.Published(artifactId),
                ArtifactRegistrationResult.Existing existing when SamePublishedContent(existing.Record, record) =>
                    new StyleProfileArtifactPublicationResult.Published(artifactId),
                ArtifactRegistrationResult.Existing => Failure(
                    "style_profile.artifact_conflict", "The artifact ID is registered with different metadata."),
                ArtifactRegistrationResult.Rejected rejected => Failure(
                    "style_profile.artifact_register_failed", rejected.Message),
                _ => Failure("style_profile.artifact_register_failed", "The artifact store returned an unsupported result.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new StyleProfileArtifactPublicationResult.Cancelled(
                "style_profile.publish_cancelled",
                "The profile publication was cancelled by the caller.");
        }
        catch (IOException exception)
        {
            return Failure("style_profile.artifact_publish_failed", exception.Message);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static async Task WriteTemporaryAsync(
        string path,
        byte[] content,
        CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync(content, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(flushToDisk: true);
    }

    private static async Task<StyleProfileArtifactPublicationResult?> VerifyExistingAsync(
        string path,
        long expectedSize,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        FileInfo file = new(path);
        if (file.Length != expectedSize)
            return Failure("style_profile.artifact_conflict", "The profile revision path contains different content.");
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string actualSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        return string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal)
            ? null
            : Failure("style_profile.artifact_conflict", "The profile revision path contains different content.");
    }

    private static ArtifactId CreateArtifactId(StyleProfile profile)
    {
        byte[] identity = Encoding.UTF8.GetBytes($"style-profile:{profile.Id}:{profile.RevisionId}");
        return new ArtifactId(new Guid(SHA256.HashData(identity).AsSpan(0, 16)));
    }

    private static bool SamePublishedContent(ArtifactRecord existing, ArtifactRecord requested) =>
        existing.ArtifactId == requested.ArtifactId
        && string.Equals(existing.ArtifactType, requested.ArtifactType, StringComparison.Ordinal)
        && string.Equals(existing.RelativePath, requested.RelativePath, StringComparison.Ordinal)
        && string.Equals(existing.Sha256, requested.Sha256, StringComparison.Ordinal)
        && existing.SizeBytes == requested.SizeBytes
        && string.Equals(existing.ToolVersion, requested.ToolVersion, StringComparison.Ordinal);

    private static StyleProfileArtifactPublicationResult.Failed Failure(string code, string message) =>
        new(code, message);
}
