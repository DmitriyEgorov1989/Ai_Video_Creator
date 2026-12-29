using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Rendering;

namespace VideoFactory.VideoProduction.IntegrationTests.Rendering;

public sealed class VersionedRenderRequestMapperTests
{
    [Fact]
    public void MapsCaptionAppearanceIntoV7WithoutAddingPathsOrCss()
    {
        ArtifactId master = ArtifactId.New();
        EditPlanRevision revision = CreateV6Revision(ArtifactId.New(), master, new string('a', 64));
        CaptionAppearance appearance = new(new CaptionRecipe(0.1m, 0.6m, 0.8m, 0.2m, 0.04m,
            CaptionWeight.Bold, "#FFFFFF", "#000000", 0m, CaptionBorder.Outline, CaptionCasing.Uppercase,
            CaptionAnimationKind.WordByWord, 1), CaptionFontPreset.Montserrat, CaptionHighlightKind.ActiveWord, "#FFFF00", 0.001m, 0.9m, true);
        revision = revision with { Presentation = revision.Presentation! with { CaptionAppearance = appearance } };

        var result = Assert.IsType<RenderRequestMappingResult.Success>(VersionedRenderRequestMapper.Map(
            revision, CreateAssets(revision, master), Path.GetFullPath("output.mp4"), new OutputEncodingProfile(4_000_000, 128_000, 2_097_152)));

        using JsonDocument document = JsonDocument.Parse(result.Json);
        JsonElement plan = document.RootElement.GetProperty("plan");
        Assert.Equal(7, plan.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Montserrat", plan.GetProperty("captionAppearance").GetProperty("fontPreset").GetString());
        Assert.Equal(0.04m, plan.GetProperty("captionAppearance").GetProperty("recipe").GetProperty("fontSizeHeightFraction").GetDecimal());
        Assert.DoesNotContain("Path", plan.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MapsPersistedV6ToRenderRequestV2UsingVerifiedArtifactAssets()
    {
        ArtifactId originalId = ArtifactId.New();
        ArtifactId masterId = ArtifactId.New();
        EditPlanRevision revision = CreateV6Revision(originalId, masterId, new string('a', 64));
        string videoPath = Path.GetFullPath("master.mp4");
        string audioPath = Path.GetFullPath("audio.m4a");
        ArtifactRecord artifact = new(
            masterId,
            "master-video",
            "data/jobs/master.mp4",
            new string('b', 64),
            123,
            null,
            originalId,
            "test",
            revision.JobId,
            revision.VariantId);
        Dictionary<ArtifactId, VerifiedRenderAsset> assets = new()
        {
            [masterId] = new(artifact, videoPath, audioPath, new FrameRate(30, 1), 2_000_000)
        };

        RenderRequestMappingResult.Success result = Assert.IsType<RenderRequestMappingResult.Success>(
            VersionedRenderRequestMapper.Map(
                revision,
                assets,
                Path.GetFullPath("output.mp4"),
                new OutputEncodingProfile(4_000_000, 128_000, 2_097_152)));

        using JsonDocument request = JsonDocument.Parse(result.Json);
        JsonElement root = request.RootElement;
        Assert.Equal(2, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(revision.JobId.ToString(), root.GetProperty("jobId").GetString());
        Assert.Equal(revision.VariantId.ToString(), root.GetProperty("variantId").GetString());
        Assert.Equal(6, root.GetProperty("plan").GetProperty("schemaVersion").GetInt32());
        Assert.Equal(revision.RevisionId.ToString(), root.GetProperty("plan").GetProperty("revisionId").GetString());
        Assert.Equal(masterId.ToString(), root.GetProperty("plan").GetProperty("video").GetProperty("clips")[0].GetProperty("sourceAssetId").GetString());
        Assert.DoesNotContain("Path", root.GetProperty("plan").GetRawText(), StringComparison.OrdinalIgnoreCase);
        JsonElement asset = Assert.Single(root.GetProperty("assets").EnumerateArray());
        Assert.Equal(masterId.ToString(), asset.GetProperty("sourceAssetId").GetString());
        Assert.Equal(videoPath, asset.GetProperty("videoPath").GetString());
        Assert.Equal(audioPath, asset.GetProperty("audioPath").GetString());
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(result.Json))),
            result.RequestHash);
    }

    [Fact]
    public void RejectsV6WhenVerifiedAssetIsMissing()
    {
        EditPlanRevision revision = CreateV6Revision(ArtifactId.New(), ArtifactId.New(), new string('a', 64));

        RenderRequestMappingResult.Failure result = Assert.IsType<RenderRequestMappingResult.Failure>(
            VersionedRenderRequestMapper.Map(
                revision,
                new Dictionary<ArtifactId, VerifiedRenderAsset>(),
                Path.GetFullPath("output.mp4"),
                new OutputEncodingProfile(4_000_000, 128_000, 2_097_152)));

        Assert.Equal("render.request_asset_missing", result.ErrorCode);
    }

    [Fact]
    public void RejectsV6WhenRecipeHashIsMissing()
    {
        ArtifactId masterId = ArtifactId.New();
        EditPlanRevision revision = CreateV6Revision(ArtifactId.New(), masterId, string.Empty);

        RenderRequestMappingResult.Failure result = Assert.IsType<RenderRequestMappingResult.Failure>(
            VersionedRenderRequestMapper.Map(
                revision,
                CreateAssets(revision, masterId),
                Path.GetFullPath("output.mp4"),
                new OutputEncodingProfile(4_000_000, 128_000, 2_097_152)));

        Assert.Equal("render.request_recipe_identity_invalid", result.ErrorCode);
    }

    [Fact]
    public void RejectsV6WhenClosedTokenIsUnknown()
    {
        ArtifactId masterId = ArtifactId.New();
        EditPlanRevision revision = CreateV6Revision(ArtifactId.New(), masterId, new string('a', 64));
        StyleExecutionProjection execution = revision.Presentation!.StyleExecution!;
        revision = revision with
        {
            Presentation = revision.Presentation with
            {
                StyleExecution = execution with
                {
                    Shots = [execution.Shots[0] with { MotionPreset = (StyleMotionPreset)999 }]
                }
            }
        };

        RenderRequestMappingResult.Failure result = Assert.IsType<RenderRequestMappingResult.Failure>(
            VersionedRenderRequestMapper.Map(
                revision,
                CreateAssets(revision, masterId),
                Path.GetFullPath("output.mp4"),
                new OutputEncodingProfile(4_000_000, 128_000, 2_097_152)));

        Assert.Equal("render.request_token_unknown", result.ErrorCode);
    }

    private static IReadOnlyDictionary<ArtifactId, VerifiedRenderAsset> CreateAssets(
        EditPlanRevision revision,
        ArtifactId masterId)
    {
        ArtifactRecord artifact = new(
            masterId,
            "master-video",
            "data/jobs/master.mp4",
            new string('b', 64),
            123,
            null,
            revision.Plan.Video.Clips[0].Mapping.OriginalAssetId,
            "test",
            revision.JobId,
            revision.VariantId);
        return new Dictionary<ArtifactId, VerifiedRenderAsset>
        {
            [masterId] = new(artifact, Path.GetFullPath("master.mp4"), null, new FrameRate(30, 1), 2_000_000)
        };
    }

    private static EditPlanRevision CreateV6Revision(
        ArtifactId originalId,
        ArtifactId masterId,
        string recipeIdentity)
    {
        JobId jobId = JobId.New();
        VariantId variantId = VariantId.New();
        RevisionId revisionId = RevisionId.New();
        SegmentId segmentId = SegmentId.New();
        EditPlan plan = new(
            3,
            jobId,
            variantId,
            revisionId,
            RevisionId.New(),
            42,
            new OutputProfile(1080, 1920, new FrameRate(30, 1), 60),
            TemplateId.Dynamic,
            new TemplateProps(CaptionPreset.None, ColorTheme.Dark, null),
            new VideoTrack([
                new VideoClip(
                    segmentId,
                    new SourceMapping(
                        originalId,
                        new OriginalRange(0, 2_000_000),
                        masterId,
                        new MasterRange(0, 2_000_000)),
                    new OutputRange(0, 60),
                    CropPreset.CenterCrop)
            ]),
            new AudioTrack([], []),
            new CaptionTrack([]),
            new OverlayTrack([]));
        ReelsStyleConfiguration style = new(
            ReelsStyle.DynamicViral,
            ReelsStyle.DynamicViral,
            CaptionHighlightMode.ActiveWord,
            CaptionAnimation.Fade,
            0.12m,
            0.2m,
            0.15m,
            6,
            false);
        ReelsPresentationPlan presentation = new(
            style,
            null,
            null,
            null,
            null,
            new PinnedStyleProfileProjection(
                StyleProfileId.New(),
                StyleProfileRevisionId.New(),
                new string('c', 64),
                [new StyleProfileProvenance("test-analyzer", "1.0.0", new string('d', 64))],
                PaletteStyle.Warm,
                CaptionLayout.LowerThird,
                CaptionPreset.Emphasis,
                TransitionKind.Cut,
                0,
                0.1m),
            new StyleExecutionProjection(
                1,
                recipeIdentity,
                [],
                [new StyleExecutionShot(
                    new OutputRange(0, 60),
                    StyleMotionPreset.Static,
                    [new StyleMotionKeyframe(0, 1m, 0m, 0m, StyleMotionEasing.Linear)])],
                [],
                []));
        EditPlanAudit audit = new(
            1,
            [.. RequiredSkills.Select(id => new EditingSkillAuditEntry(
                id,
                "1.0.0",
                EditingDecisionStatus.Applied,
                []))]);
        return new EditPlanRevision(revisionId, jobId, variantId, "plan-hash", plan, 0m, presentation, audit);
    }

    private static readonly string[] RequiredSkills =
    [
        "multi-clip-director", "semantic-story", "hook-builder", "smart-cut",
        "best-shot", "pacing-director", "speech-tightening", "caption-director",
        "visual-director", "smart-reframe", "audio-director"
    ];
}
