using System.Collections.Immutable;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Infrastructure.Analysis;
using VideoFactory.VideoProduction.Infrastructure.Processes;
using VideoFactory.VideoProduction.Infrastructure.Rendering;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Planning;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Planning;

public sealed class SavedJobPlanningReplayTests
{
    [Fact]
    public async Task ChronologicalReplayPreservesSourceAndRendersWithoutNetworkOrDatabaseWrites()
    {
        string? root = Environment.GetEnvironmentVariable("CHRONOLOGICAL_REPLAY_WORKSPACE");
        string? id = Environment.GetEnvironmentVariable("CHRONOLOGICAL_REPLAY_JOB");
        string? output = Environment.GetEnvironmentVariable("CHRONOLOGICAL_REPLAY_OUTPUT");
        if (root is null || id is null || output is null) return;
        Directory.CreateDirectory(output);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string connection = $"Data Source={Path.Combine(root, "data", "jobs.sqlite")};Mode=ReadOnly;Pooling=False";
        var job = await new SqliteJobStateStore(connection).GetAsync(new JobId(Guid.Parse(id)), CancellationToken.None);
        Assert.NotNull(job);
        var artifacts = new SqliteArtifactStore(connection);
        var saved = await artifacts.FindLatestAsync(job.JobId, "analysis-result", CancellationToken.None);
        Assert.NotNull(saved);
        var previous = JsonSerializer.Deserialize<AnalysisResult>(await File.ReadAllTextAsync(Path.Combine(root, saved.RelativePath)), options)!;
        var master = await artifacts.GetAsync(previous.MasterAssetId, CancellationToken.None);
        Assert.NotNull(master);
        using var metadata = JsonDocument.Parse(master.MetadataJson!);
        var originalMetadata = metadata.RootElement.GetProperty("originalMetadata").Deserialize<MediaMetadata>(options)!;
        var masterMetadata = metadata.RootElement.GetProperty("mediaMetadata").Deserialize<MediaMetadata>(options)!;
        string masterPath = Path.Combine(root, master.RelativePath);
        string masterHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(masterPath)));
        Assert.Equal(master.Sha256, masterHash, ignoreCase: true);
        var runner = new SystemProcessRunner();
        AnalysisService service = new(new SavedActivity(previous), new SavedSpeech(previous),
            new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromMinutes(2), 1_048_576));
        var analyzed = Assert.IsType<AnalysisExecutionResult.Succeeded>(await service.AnalyzeAsync(
            new(previous.OriginalAssetId, previous.MasterAssetId, masterPath, originalMetadata.DurationMicroseconds, masterMetadata.DurationMicroseconds), CancellationToken.None));
        Assert.Equal(4, analyzed.Analysis.SchemaVersion);
        Assert.NotNull(analyzed.Analysis.StaticIntervals);
        await File.WriteAllTextAsync(Path.Combine(output, "analysis-v4.json"), JsonSerializer.Serialize(analyzed.Analysis, options));
        ReplayProvider provider = new() { Reverse = true };
        MemoryRevisions revisions = new();
        var planner = new EditPlanPlanner(provider, new AllowFreePlanning(), revisions, new MemoryAttempts());
        var request = new PlanningRequest(job.JobId, job.VariantId, analyzed.Analysis, job.Request.Comment,
            new VideoFactory.VideoProduction.Domain.Jobs.ProductionSettings(null, job.Request.Settings.CaptionsEnabled, false,
                job.Request.Settings.Tempo, job.Request.Settings.RequestedStyle),
            new Dictionary<ArtifactId, MediaAsset> { [previous.OriginalAssetId] = new(previous.OriginalAssetId, originalMetadata), [previous.MasterAssetId] = new(previous.MasterAssetId, masterMetadata) },
            new Dictionary<TemplateId, TemplateDefinition> { [TemplateId.Dynamic] = new(TemplateId.Dynamic, [CaptionPreset.None, CaptionPreset.Minimal, CaptionPreset.Emphasis], true) },
            StyleProfile: job.StyleProfile);
        var planning = await planner.PlanAsync(request, CancellationToken.None);
        Assert.True(planning is PlanningResult.Created, planning is PlanningResult.Rejected rejected
            ? $"{rejected.ErrorCode}: {rejected.ErrorMessage}" : planning.GetType().Name);
        var planned = (PlanningResult.Created)planning;
        var clips = planned.Revision.Plan.Video.Clips;
        Assert.Equal(analyzed.Analysis.AllowedSegments.Length, clips.Length);
        foreach (var pair in clips.Zip(clips.Skip(1)))
            Assert.True(pair.First.Mapping.Original.EndMicroseconds <= pair.Second.Mapping.Original.StartMicroseconds);
        Assert.Equal(analyzed.Analysis.Speech.Sum(segment => segment.Words.Length),
            planned.Revision.Presentation!.Captions!.Groups.Sum(group => group.Words.Length));
        var mapped = Assert.IsType<RenderRequestMappingResult.Success>(VersionedRenderRequestMapper.Map(planned.Revision,
            new Dictionary<ArtifactId, VerifiedRenderAsset> { [previous.MasterAssetId] = new(master, masterPath,
                masterMetadata.AudioStreams.IsEmpty ? null : masterPath, masterMetadata.VideoStreams[0].AverageFrameRate!.Value, masterMetadata.DurationMicroseconds) },
            Path.Combine(output, "chronological.mp4"), new OutputEncodingProfile(4_000_000, 128_000, 1_000_000)));
        string requestPath = Path.Combine(output, "request.json");
        await File.WriteAllTextAsync(requestPath, mapped.Json);
        string cli = Environment.GetEnvironmentVariable("CHRONOLOGICAL_RENDER_CLI")!;
        string launcher = Path.Combine(output, "render-launcher.mjs");
        await File.WriteAllTextAsync(launcher, """
            import {dirname} from 'node:path';
            import {pathToFileURL} from 'node:url';
            const [cli, request] = process.argv.slice(2);
            process.chdir(dirname(dirname(cli)));
            process.argv = [process.execPath, cli, 'render', '--job', request];
            await import(pathToFileURL(cli).href);
            """);
        var rendered = await runner.RunAsync(new("node", [launcher, cli, requestPath], TimeSpan.FromMinutes(15), 1_048_576), CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(output, "render-stdout.log"), rendered.StandardOutput);
        await File.WriteAllTextAsync(Path.Combine(output, "render-stderr.log"), rendered.StandardError);
        Assert.True(rendered.IsSuccess, rendered.ErrorCode);
        string video = Path.Combine(output, "chronological.mp4");
        var probe = await runner.RunAsync(new("ffprobe", ["-v", "error", "-show_entries", "stream=codec_type,codec_name,width,height,avg_frame_rate,duration", "-of", "json", video], TimeSpan.FromSeconds(30), 65536), CancellationToken.None);
        Assert.True(probe.IsSuccess);
        using var media = JsonDocument.Parse(probe.StandardOutput);
        var stream = media.RootElement.GetProperty("streams").EnumerateArray().Single(item => item.GetProperty("codec_type").GetString() == "video");
        Assert.Equal(1080, stream.GetProperty("width").GetInt32());
        Assert.Equal(1920, stream.GetProperty("height").GetInt32());
        Assert.Equal("30/1", stream.GetProperty("avg_frame_rate").GetString());
        Assert.Equal("h264", stream.GetProperty("codec_name").GetString());
        var decode = await runner.RunAsync(new("ffmpeg", ["-nostdin", "-v", "error", "-xerror", "-i", video, "-f", "null", "-"], TimeSpan.FromMinutes(2), 65536), CancellationToken.None);
        Assert.True(decode.IsSuccess);
        await File.WriteAllTextAsync(Path.Combine(output, "verification.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 4, jobId = job.JobId.ToString(), chronological = true, fullDecode = true,
            retainedSegments = clips.Length, outputFrames = planned.Revision.Plan.Output.DurationFrames,
            staticIntervals = analyzed.Analysis.StaticIntervals!.Value.Length,
            sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(video))),
            sizeBytes = new FileInfo(video).Length
        }, options));
    }

    private sealed class SavedActivity(AnalysisResult analysis) : IAudioActivityDetector
    {
        public Task<AudioActivityResult> DetectAsync(AudioActivityRequest request, CancellationToken token) =>
            Task.FromResult(new AudioActivityResult(!analysis.Speech.IsEmpty, [], analysis.Pauses));
    }
    private sealed class SavedSpeech(AnalysisResult analysis) : IWhisperTranscriber
    {
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) =>
            Task.FromResult(TranscriptionResult.Succeeded(analysis.Speech));
    }
    [Fact]
    public async Task SavedAnalysisAndProfileCanBuildPlanWithoutNetworkOrPersistentWrites()
    {
        string? root = Environment.GetEnvironmentVariable("PLANNING_REPLAY_WORKSPACE");
        string? id = Environment.GetEnvironmentVariable("PLANNING_REPLAY_JOB");
        if (root is null || id is null) return;
        string connection = $"Data Source={Path.Combine(root, "data", "jobs.sqlite")};Mode=ReadOnly;Pooling=False";
        var job = await new SqliteJobStateStore(connection).GetAsync(new JobId(Guid.Parse(id)), CancellationToken.None);
        Assert.NotNull(job);
        ReplayProvider provider = new();
        MemoryRevisions revisions = new();
        EditPlanPlanner planner = new(provider, new AllowFreePlanning(), revisions, new MemoryAttempts());
        PlanningStageExecutor executor = new(planner, new SqliteArtifactStore(connection), root, 1m);

        StageExecutionResult result = await executor.ExecuteAsync(job, CancellationToken.None);

        Assert.True(result.Kind == StageExecutionKind.Completed,
            $"{result.ErrorCode}: {result.ErrorMessage}; source_us={provider.SourceMicroseconds}; output_frames={provider.OutputFrames}; durations_us={string.Join(',', provider.Durations)}");
        Assert.NotNull(revisions.Revision?.Presentation?.StyleExecution);
        Assert.Equal(provider.OutputFrames, revisions.Revision.Plan.Output.DurationFrames);
        StageExecutionResult repeated = await executor.ExecuteAsync(job, CancellationToken.None);
        Assert.Equal(StageExecutionKind.Completed, repeated.Kind);
        Assert.Equal(1, provider.Calls);
    }

    private sealed class ReplayProvider : IEditPlanProvider
    {
        public bool Reverse { get; init; }
        public long SourceMicroseconds { get; private set; }
        public int OutputFrames { get; private set; }
        public long[] Durations { get; private set; } = [];
        public int Calls { get; private set; }
        public Task<PlanningCostEstimate> EstimateCostAsync(ProviderPlanningRequest request, CancellationToken token) =>
            Task.FromResult(new PlanningCostEstimate(0m, "offline-replay", "deterministic"));
        public Task<ProviderPlanResult> CreatePlanAsync(ProviderPlanningRequest request, CancellationToken token)
        {
            Calls++;
            Durations = request.AllowedSegments.Select(segment => segment.DurationMicroseconds).ToArray();
            SourceMicroseconds = Durations.Sum();
            int frame = 0;
            ImmutableArray<ProviderVideoClip> clips = request.AllowedSegments.Select(segment =>
            {
                int start = frame;
                frame += TimelineMath.ToNearestFrameCount(segment.DurationMicroseconds, new FrameRate(30, 1));
                return new ProviderVideoClip(segment.Id, new OutputRange(start, frame), CropPreset.Fit);
            }).ToImmutableArray();
            var pacing = request.EditingEvaluation?.Decisions.OfType<PacingDecision>()
                .Where(decision => decision.Status == EditingDecisionStatus.Applied)
                .SelectMany(decision => decision.Shots).ToDictionary(shot => shot.SegmentId, shot => shot.Output);
            OutputFrames = clips.Sum(clip => pacing?.GetValueOrDefault(clip.SegmentId, clip.Output).DurationFrames ?? clip.Output.DurationFrames);
            return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(new(1, 123, Reverse ? clips.Reverse().ToImmutableArray() : clips, [], 0m)));
        }
    }

    private sealed class AllowFreePlanning : IPlanningCostPolicy
    {
        public PlanningCostDecision Decide(PlanningCostEstimate estimate, decimal actual) => new(true, false, null);
    }

    private sealed class MemoryAttempts : IPlanningAttemptStore
    {
        public Task<PlanningCostLedger> GetLedgerAsync(JobId job, VariantId variant, CancellationToken token) =>
            Task.FromResult(new PlanningCostLedger(PlanningCostLedgerState.Known, 0m, 0));
        public Task SaveAsync(PlanningAttemptRecord attempt, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class MemoryRevisions : IEditPlanRevisionStore
    {
        public EditPlanRevision? Revision { get; private set; }
        public Task<EditPlanRevision?> FindApprovedAsync(JobId job, VariantId variant, CancellationToken token) => Task.FromResult(Revision);
        public Task<EditPlanRevision?> GetAsync(RevisionId id, CancellationToken token) => Task.FromResult<EditPlanRevision?>(null);
        public Task<EditPlanRevision?> FindAsync(JobId job, VariantId variant, string hash, CancellationToken token) => Task.FromResult<EditPlanRevision?>(null);
        public Task<EditPlanRevision> SaveAsync(EditPlan plan, string hash, decimal cost, CancellationToken token) => throw new NotSupportedException();
        public Task<EditPlanRevision> CompletePlanningAsync(EditPlan plan, string hash, decimal cost,
            ReelsPresentationPlan? presentation, EditPlanAudit? audit, PlanningAttemptRecord attempt, CancellationToken token)
        {
            Revision = new(plan.RevisionId, plan.JobId, plan.VariantId, hash, plan, cost, presentation, audit);
            return Task.FromResult(Revision);
        }
    }
}
