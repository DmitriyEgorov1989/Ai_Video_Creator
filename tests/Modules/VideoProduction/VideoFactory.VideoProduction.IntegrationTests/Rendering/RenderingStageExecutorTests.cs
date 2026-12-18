using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Rendering;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Rendering;

public sealed class RenderingStageExecutorTests
{
    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(false, false, true, true, true)]
    public async Task SendsPersistedReelsPresentationWithVerifiedSourceSpecificAssetsToRenderHost(
        bool multiSource,
        bool corruptMaster,
        bool fullAudit,
        bool styleProfile,
        bool styleExecution)
    {
        string root = Path.Combine(Path.GetTempPath(), $"render-mapping-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string connectionString = $"Data Source={Path.Combine(root, "jobs.db")};Pooling=False";

        try
        {
            await new SqliteMigrationRunner(connectionString).InitializeAsync(CancellationToken.None);
            ArtifactId originalId = ArtifactId.New();
            ArtifactId masterId = ArtifactId.New();
            ArtifactId secondOriginalId = ArtifactId.New();
            ArtifactId secondMasterId = ArtifactId.New();
            await File.WriteAllBytesAsync(Path.Combine(root, "original.mp4"), [1]);
            await File.WriteAllBytesAsync(Path.Combine(root, "master.mp4"), [2]);
            await File.WriteAllBytesAsync(Path.Combine(root, "original-2.mp4"), [3]);
            await File.WriteAllBytesAsync(Path.Combine(root, "master-2.mp4"), [4]);

            SqliteArtifactStore artifacts = new(connectionString);
            await artifacts.RegisterAsync(
                new ArtifactRecord(originalId, "OriginalVideo", "original.mp4", "original-hash", 1, null, null, "test"),
                CancellationToken.None);
            await artifacts.RegisterAsync(
                new ArtifactRecord(masterId, "master-video", "master.mp4", Hash([2]), 1, null, originalId, "test"),
                CancellationToken.None);
            if (multiSource)
            {
                await artifacts.RegisterAsync(
                    new ArtifactRecord(secondOriginalId, "OriginalVideo", "original-2.mp4", "original-2-hash", 1, null, null, "test"),
                    CancellationToken.None);
                await artifacts.RegisterAsync(
                    new ArtifactRecord(secondMasterId, "master-video", "master-2.mp4", Hash([4]), 1, null, secondOriginalId, "test"),
                    CancellationToken.None);
            }

            CreateJobResult.Succeeded created = Assert.IsType<CreateJobResult.Succeeded>(
                await new CreateJobUseCase(new SqliteJobCreationStore(connectionString)).ExecuteAsync(
                    new CreateJobCommand(
                        multiSource ? [originalId, secondOriginalId] : [originalId],
                        "private-comment",
                        new ProductionSettings(null, false, false))));
            SegmentId segmentId = SegmentId.New();
            SegmentId secondSegmentId = SegmentId.New();
            SourceMapping mapping = new(
                originalId,
                new OriginalRange(2_000_000, 4_000_000),
                masterId,
                new MasterRange(2_000_000, 4_000_000));
            EditPlan plan = new(
                multiSource ? 3 : 1,
                created.JobId,
                created.VariantId,
                RevisionId.New(),
                RevisionId.New(),
                42,
                new OutputProfile(1080, 1920, new FrameRate(30, 1), 60),
                TemplateId.Dynamic,
                new TemplateProps(CaptionPreset.None, ColorTheme.Dark, null),
                new VideoTrack(multiSource
                    ? [
                        new VideoClip(segmentId, mapping with { Original = new OriginalRange(2_000_000, 3_000_000), Master = new MasterRange(2_000_000, 3_000_000) }, new OutputRange(0, 30), CropPreset.CenterCrop),
                        new VideoClip(secondSegmentId, new SourceMapping(secondOriginalId, new OriginalRange(0, 1_000_000), secondMasterId, new MasterRange(0, 1_000_000)), new OutputRange(30, 60), CropPreset.CenterCrop)
                    ]
                    : [new VideoClip(segmentId, mapping, new OutputRange(0, 60), CropPreset.CenterCrop)]),
                new AudioTrack([], []),
                new CaptionTrack([]),
                new OverlayTrack([]));
            SqliteEditPlanRevisionStore plans = new(connectionString);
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
                new CaptionDirectorDecision(
                    "caption-director", "1.0.0", EditingDecisionStatus.Applied, [],
                    [new CaptionGroup(
                        "Привет", [new CaptionWordCue("Привет", new OutputRange(0, 30))],
                        new OutputRange(0, 30), 2, CaptionHighlightMode.ActiveWord, CaptionAnimation.Fade, CaptionPlacement.BottomSafe)]),
                new VisualDirectorDecision(
                    "visual-director", "1.0.0", EditingDecisionStatus.Applied, [],
                    [new VisualEffectInstruction("zoom-1", VisualEffectKind.DynamicZoom, new OutputRange(0, 60), 0.12m, "visual-director")]),
                new SmartReframeDecision(
                    "smart-reframe", "1.0.0", EditingDecisionStatus.Applied, [],
                    [new ReframeTrack(segmentId, ReframeFallback.Center, [new ReframeKeyframe(0, 0.25m, 0.5m, 1.1m)])]),
                new AudioDirectorDecision(
                    "audio-director", "1.0.0", EditingDecisionStatus.Applied, [],
                    -18m, -2m, 6, 6, true, null, null),
                styleProfile
                    ? new PinnedStyleProfileProjection(
                        new StyleProfileId(new Guid("11111111-1111-1111-1111-111111111111")),
                        new StyleProfileRevisionId(new Guid("22222222-2222-2222-2222-222222222222")),
                        new string('a', 64),
                        [new StyleProfileProvenance("test-analyzer", "1.0.0", new string('b', 64))],
                        PaletteStyle.Warm,
                        CaptionLayout.LowerThird,
                        CaptionPreset.Emphasis,
                        TransitionKind.Dissolve,
                        6,
                        0.1m)
                    : null,
                styleExecution
                    ? new StyleExecutionProjection(
                        1,
                        new string('a', 64),
                        [30],
                        [
                            new StyleExecutionShot(
                                new OutputRange(0, 30),
                                StyleMotionPreset.SubtlePan,
                                [
                                    new StyleMotionKeyframe(0, 1.04m, -0.04m, 0m, StyleMotionEasing.EaseInOut),
                                    new StyleMotionKeyframe(29, 1.04m, 0.04m, 0m, StyleMotionEasing.EaseInOut)
                                ]),
                            new StyleExecutionShot(
                                new OutputRange(30, 60),
                                StyleMotionPreset.Static,
                                [new StyleMotionKeyframe(30, 1m, 0m, 0m, StyleMotionEasing.Linear)])
                        ],
                        [new StyleExecutionTransition(30, TransitionKind.Cut, 0, StyleTransitionDirection.None)],
                        [new EditingDecisionReason(
                            "style.caption_measurement_unavailable",
                            "Reference caption measurement is unavailable: WindowsOcrUnavailable.")])
                    : null);
            EditPlanAudit? audit = fullAudit
                ? new EditPlanAudit(1,
                [
                    .. new[]
                    {
                        "multi-clip-director", "semantic-story", "hook-builder", "smart-cut",
                        "best-shot", "pacing-director", "speech-tightening", "caption-director",
                        "visual-director", "smart-reframe", "audio-director"
                    }.Select(id => new EditingSkillAuditEntry(
                        id,
                        "1.0.0",
                        id == "speech-tightening" ? EditingDecisionStatus.Unavailable : EditingDecisionStatus.Applied,
                        [new EditingDecisionReason("decision.recorded", "Decision recorded.")]))
                ])
                : null;
            await plans.SaveAsync(plan, "plan-hash", 0m, presentation, audit, CancellationToken.None);

            await using (SqliteConnection connection = new(connectionString))
            {
                await connection.OpenAsync();
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "UPDATE jobs SET stage = $stage, current_approved_edit_plan_revision_id = $revision WHERE job_id = $jobId;";
                command.Parameters.AddWithValue("$stage", (int)ProductionStage.Rendering);
                command.Parameters.AddWithValue("$revision", plan.RevisionId.ToString());
                command.Parameters.AddWithValue("$jobId", created.JobId.ToString());
                await command.ExecuteNonQueryAsync();
            }

            CapturingRenderHost host = new();
            CapturingAudio audioBuilder = new();
            CapturingNormalizer normalizer = new();
            RenderingStageExecutor executor = new(
                plans,
                artifacts,
                host,
                audioBuilder,
                normalizer,
                new Probe(),
                root,
                TimeSpan.FromSeconds(5),
                4096,
                50_000_000,
                48_000,
                "stereo",
                -16,
                -1,
                new OutputEncodingProfile(4_000_000, 128_000, 2_097_152));
            if (corruptMaster)
                await File.WriteAllBytesAsync(Path.Combine(root, "master.mp4"), [9]);

            StageExecutionResult result = await executor.ExecuteAsync(
                (await new SqliteJobStateStore(connectionString).GetAsync(created.JobId, CancellationToken.None))!,
                CancellationToken.None);

            if (corruptMaster)
            {
                Assert.Equal(StageExecutionKind.Permanent, result.Kind);
                Assert.Equal("render.master_file_changed", result.ErrorCode);
                Assert.Equal(0, host.RenderCount);
                Assert.Empty(audioBuilder.Requests);
                return;
            }

            Assert.Equal(StageExecutionKind.Completed, result.Kind);
            Assert.Equal(1, normalizer.Calls);
            using JsonDocument request = JsonDocument.Parse(Assert.IsType<string>(host.RequestJson));
            JsonElement serializedPlan = request.RootElement.GetProperty("plan");
            Assert.Equal(multiSource || fullAudit ? 2 : 1, request.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(styleExecution ? 6 : styleProfile ? 5 : fullAudit ? 4 : multiSource ? 3 : 2, serializedPlan.GetProperty("schemaVersion").GetInt32());
            if (fullAudit)
            {
                JsonElement skills = serializedPlan.GetProperty("skills");
                Assert.Equal(11, skills.GetArrayLength());
                Assert.Contains(skills.EnumerateArray(), skill =>
                    skill.GetProperty("id").GetString() == "speech-tightening"
                    && skill.GetProperty("status").GetString() == "unavailable"
                    && skill.GetProperty("reasons").GetArrayLength() == 1);
            }
            if (styleProfile)
            {
                JsonElement serializedProfile = serializedPlan.GetProperty("styleProfile");
                Assert.Equal("11111111111111111111111111111111", serializedProfile.GetProperty("id").GetString());
                Assert.Equal(new string('a', 64), serializedProfile.GetProperty("fingerprint").GetString());
                Assert.Equal("test-analyzer", serializedProfile.GetProperty("provenance")[0].GetProperty("analyzerId").GetString());
                JsonElement stylePresentation = serializedPlan.GetProperty("presentation");
                Assert.Equal("Warm", stylePresentation.GetProperty("palette").GetString());
                Assert.Equal("LowerThird", stylePresentation.GetProperty("captions").GetProperty("layout").GetString());
                Assert.Equal("emphasis", stylePresentation.GetProperty("captions").GetProperty("preset").GetString());
                Assert.Equal("Dissolve", stylePresentation.GetProperty("transition").GetProperty("kind").GetString());
                Assert.Equal(6, stylePresentation.GetProperty("transition").GetProperty("durationFrames").GetInt32());
                Assert.Equal(0.1m, stylePresentation.GetProperty("zoom").GetProperty("amount").GetDecimal());
            }
            if (styleExecution)
            {
                Assert.Equal("Inter", serializedPlan.GetProperty("presentation").GetProperty("fontPreset").GetString());
                JsonElement execution = serializedPlan.GetProperty("styleExecution");
                Assert.Equal(1, execution.GetProperty("projectionVersion").GetInt32());
                Assert.Equal(new string('a', 64), execution.GetProperty("recipeIdentity").GetString());
                Assert.Equal(30, execution.GetProperty("transitions")[0].GetProperty("boundaryFrame").GetInt32());
                Assert.Equal("cut", execution.GetProperty("transitions")[0].GetProperty("kind").GetString());
                Assert.Equal(1.04m, execution.GetProperty("shots")[0].GetProperty("motionKeyframes")[0].GetProperty("scale").GetDecimal());
                Assert.Equal("style.caption_measurement_unavailable", execution.GetProperty("fallbackReasons")[0].GetProperty("code").GetString());
            }
            Assert.Equal("instagram-reels", serializedPlan.GetProperty("profile").GetString());
            Assert.Equal("dynamic-viral", serializedPlan.GetProperty("style").GetProperty("resolved").GetString());
            JsonElement clip = serializedPlan.GetProperty("video").GetProperty("clips")[0];
            Assert.Equal(masterId.ToString(), clip.GetProperty("sourceAssetId").GetString());
            Assert.Equal(2_000_000, clip.GetProperty("source").GetProperty("startMicroseconds").GetInt64());
            Assert.Equal(multiSource ? 3_000_000 : 4_000_000, clip.GetProperty("master").GetProperty("endMicroseconds").GetInt64());
            Assert.Equal(0.25m, clip.GetProperty("crop").GetProperty("keyframes")[0].GetProperty("focalX").GetDecimal());
            Assert.Equal("visual-director", serializedPlan.GetProperty("effects")[0].GetProperty("sourceSkillId").GetString());
            Assert.Equal("Привет", serializedPlan.GetProperty("captions").GetProperty("groups")[0].GetProperty("text").GetString());
            Assert.Equal(-18m, serializedPlan.GetProperty("audio").GetProperty("targetLoudnessLufs").GetDecimal());

            bool modernRequest = multiSource || fullAudit;
            JsonElement masterAsset = Assert.Single(
                request.RootElement.GetProperty("assets").EnumerateArray(),
                asset => asset.GetProperty(modernRequest ? "sourceAssetId" : "id").GetString() == masterId.ToString());
            Assert.Equal(masterId.ToString(), masterAsset.GetProperty(modernRequest ? "sourceAssetId" : "id").GetString());
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "master.mp4")), masterAsset.GetProperty(modernRequest ? "videoPath" : "path").GetString());
            Assert.Equal(30, masterAsset.GetProperty("frameRate").GetProperty("numerator").GetInt32());
            Assert.Equal(1, masterAsset.GetProperty("frameRate").GetProperty("denominator").GetInt32());
            if (multiSource)
            {
                JsonElement silentAsset = Assert.Single(
                    request.RootElement.GetProperty("assets").EnumerateArray(),
                    asset => asset.GetProperty("sourceAssetId").GetString() == secondMasterId.ToString());
                Assert.Equal(JsonValueKind.Null, silentAsset.GetProperty("audioPath").ValueKind);
            }
            Assert.Single(audioBuilder.Requests);
            Assert.All(audioBuilder.Requests, audioRequest =>
            {
                Assert.Equal(-18, audioRequest.TargetLoudnessLufs);
                Assert.Equal(-2, audioRequest.TruePeakDbtp);
                Assert.True(audioRequest.Denoise);
            });

            ArtifactRecord rendered = Assert.IsType<ArtifactRecord>(
                await artifacts.FindLatestAsync(created.JobId, created.VariantId, "render-output", CancellationToken.None));
            using JsonDocument renderMetadata = JsonDocument.Parse(Assert.IsType<string>(rendered.MetadataJson));
            Assert.Equal("plan-hash", renderMetadata.RootElement.GetProperty("planHash").GetString());
            Assert.Equal(
                Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(host.RequestJson!))),
                renderMetadata.RootElement.GetProperty("requestHash").GetString());

            StageExecutionResult repeat = await executor.ExecuteAsync(
                (await new SqliteJobStateStore(connectionString).GetAsync(created.JobId, CancellationToken.None))!,
                CancellationToken.None);
            Assert.Equal(StageExecutionKind.Completed, repeat.Kind);
            Assert.Equal(1, host.RenderCount);
            Assert.Equal(1, normalizer.Calls);
            Assert.Single(audioBuilder.Requests);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class CapturingRenderHost : IRenderHostAdapter
    {
        public string? RequestJson { get; private set; }
        public int RenderCount { get; private set; }

        public async Task<RenderHostResult> RenderAsync(RenderHostRequest request, CancellationToken cancellationToken)
        {
            RenderCount++;
            RequestJson = await File.ReadAllTextAsync(request.RequestFilePath, cancellationToken);
            await File.WriteAllBytesAsync(request.ExpectedOutputPath, [1], cancellationToken);
            return RenderHostResult.Succeeded(request.ExpectedOutputPath, 60, [], string.Empty, string.Empty);
        }
    }

    private sealed class Probe : IMediaProbe
    {
        public Task<MediaProbeResult> ProbeAsync(ProbeRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(MediaProbeResult.Succeeded(new MediaMetadata(
                "mp4",
                5_000_000,
                [new VideoStreamMetadata(0, "h264", 1080, 1920, new FrameRate(30, 1), false, 0)],
                request.FilePath.EndsWith("master-2.mp4", StringComparison.OrdinalIgnoreCase)
                    ? []
                    : [new AudioStreamMetadata(1, "aac", 48_000, 2)])));
    }

    private sealed class CapturingAudio : IAudioStemBuilder
    {
        public List<AudioStemRequest> Requests { get; } = [];

        public async Task<AudioStemResult> BuildAsync(AudioStemRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            await File.WriteAllBytesAsync(request.OutputPath, [3], cancellationToken);
            return AudioStemResult.Created(request.OutputPath);
        }
    }

    private sealed class CapturingNormalizer : IRenderOutputNormalizer
    {
        public int Calls { get; private set; }

        public async Task<RenderOutputNormalizationResult> NormalizeAsync(
            RenderOutputNormalizationRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(-18, request.TargetLoudnessLufs);
            Assert.Equal(-2, request.MaximumTruePeakDbtp);
            await File.WriteAllBytesAsync(request.OutputPath, [2], cancellationToken);
            return new(true, null, null);
        }
    }

    private static string Hash(byte[] content) =>
        Convert.ToHexStringLower(SHA256.HashData(content));
}
