using System.Security.Cryptography;
using System.Text;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.Infrastructure.Rendering;

/// <summary>Проверенный источник для формирования asset map render-host.</summary>
/// <param name="Artifact">Зарегистрированный артефакт, из которого получен video path.</param>
/// <param name="VideoPath">Проверенный абсолютный путь к видео.</param>
/// <param name="AudioPath">Контролируемый абсолютный путь к audio stem или <see langword="null"/>.</param>
/// <param name="FrameRate">Подтверждённая частота кадров.</param>
/// <param name="DurationMicroseconds">Подтверждённая длительность в микросекундах.</param>
internal sealed record VerifiedRenderAsset(
    ArtifactRecord Artifact,
    string VideoPath,
    string? AudioPath,
    FrameRate FrameRate,
    long DurationMicroseconds);

/// <summary>Результат проекции сохранённой ревизии в versioned render request.</summary>
internal abstract record RenderRequestMappingResult
{
    /// <summary>Успешная проекция и SHA-256 точного JSON request.</summary>
    internal sealed record Success(string Json, string RequestHash) : RenderRequestMappingResult;

    /// <summary>Ожидаемая ошибка контракта, не допускающая запуск render-host.</summary>
    internal sealed record Failure(string ErrorCode, string ErrorMessage) : RenderRequestMappingResult;
}

/// <summary>Проверяет и проецирует persisted Edit Plan в wire-контракт render-host.</summary>
internal static class VersionedRenderRequestMapper
{
    internal static RenderRequestMappingResult Map(
        EditPlanRevision revision,
        IReadOnlyDictionary<ArtifactId, VerifiedRenderAsset> assets,
        string outputPath,
        OutputEncodingProfile encodingProfile)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(encodingProfile);

        if (revision.Plan.JobId != revision.JobId
            || revision.Plan.VariantId != revision.VariantId
            || revision.Plan.RevisionId != revision.RevisionId)
        {
            return Failure("render.request_identity_mismatch", "The persisted edit plan identity does not match its revision.");
        }

        ArtifactId[] requiredAssetIds = [.. revision.Plan.Video.Clips
            .Select(clip => clip.Mapping.MasterAssetId)
            .Distinct()];
        foreach (ArtifactId assetId in requiredAssetIds)
        {
            if (!assets.ContainsKey(assetId))
                return Failure("render.request_asset_missing", $"The verified asset map does not contain master artifact '{assetId}'.");
        }
        foreach ((ArtifactId assetId, VerifiedRenderAsset asset) in assets)
        {
            if (asset.Artifact.ArtifactId != assetId
                || !SafeFileTree.IsSafeRelativePath(asset.Artifact.RelativePath)
                || asset.Artifact.SizeBytes is not > 0
                || string.IsNullOrWhiteSpace(asset.Artifact.Sha256)
                || !Path.IsPathFullyQualified(asset.VideoPath)
                || asset.AudioPath is not null && !Path.IsPathFullyQualified(asset.AudioPath))
            {
                return Failure("render.request_asset_invalid", $"The verified asset map contains an invalid artifact record for '{assetId}'.");
            }
        }
        if (requiredAssetIds.Length > 0 && assets.Count != requiredAssetIds.Length)
            return Failure("render.request_asset_invalid", "The verified asset map must contain exactly the artifacts used by the edit plan.");

        if (!Path.IsPathFullyQualified(outputPath))
            return Failure("render.request_output_path_invalid", "The render output path must be absolute.");

        StyleExecutionProjection? execution = revision.Presentation?.StyleExecution;
        if (execution is not null)
        {
            if (string.IsNullOrEmpty(execution.RecipeIdentity)
                || execution.RecipeIdentity.Length != 64
                || execution.RecipeIdentity.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            {
                return Failure("render.request_recipe_identity_invalid", "Edit Plan V6 requires a lowercase SHA-256 recipe identity.");
            }
            if (execution.Shots.Any(shot => !Enum.IsDefined(shot.MotionPreset)
                    || shot.MotionKeyframes.Any(keyframe => !Enum.IsDefined(keyframe.Easing)))
                || execution.Transitions.Any(transition => transition.Kind is not (
                        TransitionKind.Cut or TransitionKind.Dissolve or TransitionKind.Fade or TransitionKind.Wipe)
                    || !Enum.IsDefined(transition.Direction)))
            {
                return Failure("render.request_token_unknown", "Edit Plan V6 contains an unknown closed-set token.");
            }
        }

        try
        {
            string json = RenderRequestContractProjection.BuildRequestJson(revision, assets, outputPath, encodingProfile);
            string requestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            return new RenderRequestMappingResult.Success(json, requestHash);
        }
        catch (InvalidOperationException exception)
        {
            return Failure("render.request_mapping_invalid", exception.Message);
        }
        catch (ArgumentOutOfRangeException exception)
        {
            return Failure("render.request_token_unknown", exception.Message);
        }
    }

    private static RenderRequestMappingResult.Failure Failure(string code, string message) => new(code, message);
}
