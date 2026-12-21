using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VideoFactory.Bot.Configuration;
using VideoFactory.Bot.Telegram;
using VideoFactory.VideoProduction.Application.Acceptance;
using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Jobs.Queue;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Application.Stages;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Analysis;
using VideoFactory.VideoProduction.Infrastructure.Acceptance;
using VideoFactory.VideoProduction.Infrastructure.Delivery;
using VideoFactory.VideoProduction.Infrastructure.Media;
using VideoFactory.VideoProduction.Infrastructure.Packaging;
using VideoFactory.VideoProduction.Infrastructure.Pipeline;
using VideoFactory.VideoProduction.Infrastructure.Planning;
using VideoFactory.VideoProduction.Infrastructure.QualityAssurance;
using VideoFactory.VideoProduction.Infrastructure.Queue;
using VideoFactory.VideoProduction.Infrastructure.Rendering;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.Infrastructure.Processes;
using VideoFactory.VideoProduction.IntegrationTests.Media;

namespace VideoFactory.Bot.Tests.Acceptance;

public sealed class TelegramToDeliveryAcceptanceTests
{
    [ContainerHostTheory]
    [InlineData(ProductionStage.Preparation, "ffmpeg")]
    [InlineData(ProductionStage.Analysis, "python")]
    [InlineData(ProductionStage.Rendering, "node")]
    public async Task HostSigtermPreservesStageAndStopsChildAcrossRestart(ProductionStage stage, string childName)
    {
        if (!OperatingSystem.IsLinux()) return;
        string source = Path.Combine(Path.GetTempPath(), $"container-source-{Guid.NewGuid():N}.mp4");
        string tools = Path.Combine("/source", $".container-tools-{Guid.NewGuid():N}");
        SystemProcessRunner runner = new();
        ProcessExecutionResult generated = await runner.RunAsync(new ProcessStartRequest("ffmpeg",
            ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=320x568:r=30:d=20",
             "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20", "-shortest",
             "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", source], TimeSpan.FromSeconds(30), 65_536), CancellationToken.None);
        Assert.True(generated.IsSuccess, generated.StandardError);

        try
        {
            await using Fixture fixture = await Fixture.CreateAsync([source], null);
            await fixture.SendTelegramInputAsync();
            while ((await fixture.State.GetAsync(fixture.JobId, CancellationToken.None))!.Progress.Stage != stage)
            {
                Assert.True(await fixture.Processor.ProcessNextAsync("seed", TimeSpan.FromSeconds(3),
                    TimeSpan.FromSeconds(1), 3, CancellationToken.None));
            }
            EditPlanRevision? approved = await fixture.PlanRevisions.FindApprovedAsync(fixture.JobId,
                (await fixture.State.GetAsync(fixture.JobId, CancellationToken.None))!.VariantId, CancellationToken.None);
            // Docker mounts /tmp with noexec; trusted test executables stay outside it.
            Directory.CreateDirectory(tools);
            string slowFfmpeg = Path.Combine(tools, "slow-ffmpeg.py");
            await File.WriteAllTextAsync(slowFfmpeg,
                "#!/usr/bin/python3\nimport os,sys\nos.execv('/usr/bin/ffmpeg',['ffmpeg','-readrate','0.01',*sys.argv[1:]])\n");
            File.SetUnixFileMode(slowFfmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            for (int visit = 1; visit <= 2; visit++)
            {
                using Process host = StartContainerHost(fixture.Root, stage == ProductionStage.Preparation ? slowFfmpeg : "ffmpeg");
                Task<string> output = host.StandardOutput.ReadToEndAsync();
                Task<string> error = host.StandardError.ReadToEndAsync();
                try
                {
                    int childPid = await WaitForHostChildAsync(host, childName);
                    int? browserPid = null;
                    if (stage == ProductionStage.Rendering)
                    {
                        using Process node = Process.GetProcessById(childPid);
                        browserPid = await WaitForHostChildAsync(node, "chrome");
                    }
                    ProcessExecutionResult signal = await runner.RunAsync(new ProcessStartRequest("kill",
                        ["-TERM", host.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)],
                        TimeSpan.FromSeconds(5), 4096), CancellationToken.None);
                    Assert.True(signal.IsSuccess, signal.ErrorMessage);
                    await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    Assert.Equal(0, host.ExitCode);
                    using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
                    while (Directory.Exists($"/proc/{childPid}")
                        || browserPid is int browser && Directory.Exists($"/proc/{browser}"))
                        await Task.Delay(20, deadline.Token);

                    JobCreationRecord job = (await fixture.State.GetAsync(fixture.JobId, CancellationToken.None))!;
                    Assert.Equal(stage, job.Progress.Stage);
                    StageAttemptRecord attempt = (await fixture.Attempts.GetLatestAsync(fixture.JobId, stage, CancellationToken.None))!;
                    Assert.Equal(StageAttemptStatus.Cancelled, attempt.Status);
                    Assert.Equal("HOST_STOPPING", attempt.ErrorCode);
                    Assert.Equal(visit, attempt.AttemptNumber);
                    Assert.Equal(approved?.RevisionId, (await fixture.PlanRevisions.FindApprovedAsync(
                        fixture.JobId, job.VariantId, CancellationToken.None))?.RevisionId);
                    Assert.DoesNotContain(Directory.GetFiles(fixture.Root, "*.mp4", SearchOption.AllDirectories),
                        path => path.Contains(Path.DirectorySeparatorChar + "final" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
                }
                catch (Exception exception)
                {
                    StageAttemptRecord? attempt = await fixture.Attempts.GetLatestAsync(fixture.JobId, stage, CancellationToken.None);
                    throw new InvalidOperationException($"Host stage diagnostic [{attempt?.ErrorCode}]: {attempt?.ErrorMessage}", exception);
                }
                finally
                {
                    if (!host.HasExited) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
                    await output;
                    await error;
                }
            }
        }
        finally
        {
            File.Delete(source);
            if (Directory.Exists(tools)) Directory.Delete(tools, true);
        }
    }

    private static Process StartContainerHost(string workspace, string ffmpeg)
    {
        ProcessStartInfo start = new("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Environment.GetEnvironmentVariable("CONTAINER_HOST_DLL")!);
        start.WorkingDirectory = "/opt/video-factory/render-host";
        start.Environment["Paths__WorkspaceRoot"] = workspace;
        start.Environment["Storage__DataRoot"] = ".";
        start.Environment["Storage__MinimumFreeBytes"] = "1";
        start.Environment["FFmpeg__FfmpegPath"] = ffmpeg;
        start.Environment["Worker__HeartbeatIntervalSeconds"] = "1";
        start.Environment["Worker__LeaseTimeoutSeconds"] = "3";
        start.Environment["Worker__PollIntervalSeconds"] = "1";
        start.Environment["Telegram__BotToken"] = "123456:container-acceptance-placeholder";
        start.Environment["Telegram__AllowedUserId"] = "123456789";
        start.Environment["AiApi__Provider"] = "deepseek";
        start.Environment["AiApi__ApiKey"] = "container-acceptance-placeholder";
        start.Environment["AiApi__Model"] = "deepseek-flash";
        start.Environment["Logging__LogLevel__VideoFactory.Bot.Telegram.TelegramPollingService"] = "None";
        return Process.Start(start)!;
    }

    private static async Task<int> WaitForHostChildAsync(Process host, string childName)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));
        while (!host.HasExited)
        {
            foreach (Process child in Process.GetProcesses())
            {
                using (child)
                {
                    try
                    {
                        string parent = File.ReadLines($"/proc/{child.Id}/status").Single(line => line.StartsWith("PPid:", StringComparison.Ordinal));
                        if (int.Parse(parent[5..].Trim(), System.Globalization.CultureInfo.InvariantCulture) == host.Id
                            && File.ResolveLinkTarget($"/proc/{child.Id}/exe", false)?.Name.StartsWith(childName, StringComparison.Ordinal) == true)
                            return child.Id;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            await Task.Delay(20, deadline.Token);
        }
        throw new Xunit.Sdk.XunitException($"Host exited before starting {childName}; exit code {host.ExitCode}.");
    }

    [MediaAcceptanceTheory]
    [InlineData("speech.mp4", null, 1)]
    [InlineData("speech.mp4", "landscape-short.mp4", 2)]
    [InlineData("landscape.mp4", null, 1)]
    [InlineData("portrait-24fps.mp4", null, 1)]
    [InlineData("portrait-60fps.mp4", null, 1)]
    [InlineData("portrait-rotated.mp4", null, 1)]
    public Task PositiveSpeechMatrixReachesVerifiedDelivery(
        string firstSource,
        string? secondSource,
        int expectedUsedSourceCount)
    {
        string? mediaRoot = Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT");
        string[] sources = secondSource is null
            ? [Path.Combine(mediaRoot!, firstSource)]
            : [Path.Combine(mediaRoot!, firstSource), Path.Combine(mediaRoot!, secondSource)];
        return RunPositiveFlowAsync(sources, null, expectedUsedSourceCount, expectAudibleOutput: true);
    }

    [WhisperMediaAcceptanceFact]
    public Task SpeechWithRealWhisperReachesVerifiedDelivery() =>
        RunPositiveFlowAsync(
            [Path.Combine(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")!, "speech.mp4")],
            Environment.GetEnvironmentVariable("WHISPER_TEST_PYTHON")!, 1, expectAudibleOutput: true);

    [MediaAcceptanceFact]
    public Task RepeatedTakeIsExcludedFromDeliveredMp4() =>
        RunPositiveFlowAsync(
            [
                Path.Combine(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")!, "similar-take-a.mp4"),
                Path.Combine(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")!, "similar-take-b.mp4")
            ],
            null,
            1,
            expectAudibleOutput: true);

    [MediaAcceptanceFact]
    public Task NoSpeechSingleSourceReachesVerifiedDelivery() =>
        RunPositiveFlowAsync(
            [Path.Combine(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")!, "no-speech.mp4")],
            "python",
            1,
            expectAudibleOutput: false);

    private static async Task RunPositiveFlowAsync(
        IReadOnlyList<string> sources,
        string? whisperPython,
        int expectedUsedSourceCount,
        bool expectAudibleOutput)
    {
        Assert.All(sources, source => Assert.True(File.Exists(source), $"Acceptance media is missing: {source}"));
        string repositoryRoot = Fixture.RepositoryRoot();
        Assert.True(File.Exists(Path.Combine(repositoryRoot, "render-host", "dist", "cli.js")), "Build render-host before running this acceptance test.");

        await using Fixture fixture = await Fixture.CreateAsync(sources, whisperPython);
        await fixture.SendTelegramInputAsync(restartBeforeDone: true);

        for (int i = 0; i < 32; i++)
        {
            await fixture.Processor.ProcessNextAsync("acceptance-worker", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 3, CancellationToken.None);
            JobCreationRecord? current = await fixture.State.GetAsync(fixture.JobId, CancellationToken.None);
            if (current?.Progress.Status == JobStatus.Completed)
            {
                break;
            }
        }

        JobCreationRecord completed = Assert.IsType<JobCreationRecord>(await fixture.State.GetAsync(fixture.JobId, CancellationToken.None));
        StageAttemptRecord? failedAttempt = await fixture.Attempts.GetLatestAsync(
            fixture.JobId, completed.Progress.Stage, CancellationToken.None);
        Assert.True(completed.Progress.Status == JobStatus.Completed,
            $"root={fixture.Root}; stage={completed.Progress.Stage}; error={failedAttempt?.ErrorCode}; message={failedAttempt?.ErrorMessage}; process={fixture.Runner.LastRequest?.FileName} {string.Join(' ', fixture.Runner.LastRequest?.Arguments ?? [])}; stderr={fixture.Runner.LastResult?.StandardError}");
        Assert.Equal(ProductionStage.Delivery, completed.Progress.Stage);
        Assert.Equal(sources.Count, completed.Request.SourceAssetIds.Length);
        ArtifactRecord final = Assert.IsType<ArtifactRecord>(await fixture.Artifacts.FindLatestAsync(fixture.JobId, "final-mp4", CancellationToken.None));
        ArtifactRecord render = Assert.IsType<ArtifactRecord>(await fixture.Artifacts.FindLatestAsync(fixture.JobId, "render-output", CancellationToken.None));
        ArtifactRecord qa = Assert.IsType<ArtifactRecord>(await fixture.Artifacts.FindLatestAsync(fixture.JobId, "qa-report", CancellationToken.None));
        ArtifactRecord manifest = Assert.IsType<ArtifactRecord>(await fixture.Artifacts.FindLatestAsync(fixture.JobId, "manifest", CancellationToken.None));
        EditPlanRevision approvedPlan = Assert.IsType<EditPlanRevision>(await fixture.PlanRevisions.FindApprovedAsync(
            fixture.JobId, completed.VariantId, CancellationToken.None));
        Assert.Single(fixture.Delivery.Files);
        Assert.Equal(expectedUsedSourceCount, approvedPlan.Plan.Video.Clips
            .Select(clip => clip.Mapping.MasterAssetId)
            .Distinct()
            .Count());
        using (JsonDocument renderMetadata = JsonDocument.Parse(render.MetadataJson!))
        {
            Assert.Equal(sources.Count, renderMetadata.RootElement.GetProperty("sources").GetArrayLength());
        }

        string finalPath = Path.Combine(fixture.Root, final.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        byte[] finalBytes = await File.ReadAllBytesAsync(finalPath);
        Assert.Equal(final.Sha256, Convert.ToHexStringLower(SHA256.HashData(finalBytes)));
        Assert.Equal(finalBytes, fixture.Delivery.Files.Single());
        StageExecutionResult repeatedDelivery = await fixture.DeliveryExecutor.ExecuteAsync(completed, CancellationToken.None);
        Assert.Equal(StageExecutionKind.Completed, repeatedDelivery.Kind);
        Assert.Single(fixture.Delivery.Files);
        Assert.Equal(1, await fixture.CountDeliveryReceiptsAsync());

        string manifestPath = Path.Combine(fixture.Root, manifest.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        using JsonDocument manifestDocument = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        JsonElement manifestRoot = manifestDocument.RootElement;
        Assert.Equal(2, manifestRoot.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(fixture.JobId.ToString(), GetIdentifier(manifestRoot.GetProperty("jobId")));
        Assert.Equal(completed.VariantId.ToString(), GetIdentifier(manifestRoot.GetProperty("variantId")));
        Assert.Equal(approvedPlan.RevisionId.ToString(), GetIdentifier(manifestRoot.GetProperty("planRevisionId")));
        Assert.Equal(approvedPlan.PlanHash, manifestRoot.GetProperty("planHash").GetString());
        Assert.Equal(render.ArtifactId.ToString(), GetIdentifier(manifestRoot.GetProperty("render").GetProperty("artifactId")));
        Assert.Equal(qa.ArtifactId.ToString(), GetIdentifier(manifestRoot.GetProperty("qa").GetProperty("artifactId")));
        Assert.Equal(final.ArtifactId.ToString(), GetIdentifier(manifestRoot.GetProperty("final").GetProperty("artifactId")));
        Assert.Equal(final.Sha256, manifestRoot.GetProperty("final").GetProperty("sha256").GetString());
        Assert.Equal(finalBytes.LongLength, manifestRoot.GetProperty("final").GetProperty("sizeBytes").GetInt64());
        Assert.Equal(11, manifestRoot.GetProperty("audit").GetProperty("skillCount").GetInt32());
        Assert.Equal(
            EditPlanRevisionIdentity.CalculateAuditHash(Assert.IsType<EditPlanAudit>(approvedPlan.Audit)),
            manifestRoot.GetProperty("audit").GetProperty("sha256").GetString());
        JsonElement criticChain = manifestRoot.GetProperty("criticChain");
        Assert.NotEmpty(criticChain.EnumerateArray());
        Assert.Equal("accepted", criticChain.EnumerateArray().Last().GetProperty("status").GetString());

        MediaProbeResult probe = await fixture.Probe.ProbeAsync(new ProbeRequest(finalPath, TimeSpan.FromMinutes(1), 65_536), CancellationToken.None);
        Assert.True(probe.IsSuccess, probe.ErrorMessage);
        Assert.NotNull(probe.Metadata);
        var video = Assert.Single(probe.Metadata!.VideoStreams);
        var audio = Assert.Single(probe.Metadata.AudioStreams);
        Assert.Equal("h264", video.Codec);
        Assert.Equal(1080, video.Width);
        Assert.Equal(1920, video.Height);
        Assert.Equal(new FrameRate(30, 1), video.AverageFrameRate);
        Assert.Equal("aac", audio.Codec);
        if (expectAudibleOutput)
        {
            Assert.True(probe.Metadata.DurationMicroseconds < 20_000_000,
                $"Speech pauses were not tightened; output duration is {probe.Metadata.DurationMicroseconds} microseconds.");
            Assert.NotEmpty(Assert.IsType<CaptionDirectorDecision>(approvedPlan.Presentation?.Captions).Groups);
        }
        RgbSample middleFrame = await MediaMeasurements.SampleRegionAsync(
            new SystemProcessRunner(),
            finalPath,
            TimeSpan.FromTicks(probe.Metadata.DurationMicroseconds * 5),
            new PixelRegion(0, 0, 1080, 1920),
            CancellationToken.None);
        MontageQualityAssertions.RequireNonBlack("delivered MP4 middle frame", middleFrame, 10);
        MediaDecodeResult decode = await fixture.Decode.VerifyAsync(new MediaDecodeRequest(finalPath, TimeSpan.FromMinutes(2), 65_536), CancellationToken.None);
        Assert.True(decode.IsSuccess, decode.ErrorMessage);
        // Отдельная секунда реальной речи может быть паузой; наличие звука проверяем по всей дорожке.
        ToneMeasurement audioSample = await MediaMeasurements.MeasureToneAsync(
            new SystemProcessRunner(),
            finalPath,
            TimeSpan.Zero,
            TimeSpan.FromTicks(probe.Metadata.DurationMicroseconds * 10),
            CancellationToken.None);
        if (expectAudibleOutput)
            Assert.True(audioSample.RmsDecibels > -60, $"Expected audible output, got {audioSample.RmsDecibels:0.##} dBFS.");
        else
            Assert.Equal(double.NegativeInfinity, audioSample.RmsDecibels);

        AcceptanceEvidenceReport evidence = await new AcceptanceEvidenceCollector(
            new SqliteAcceptanceEvidenceSource(Path.Combine(fixture.Root, "jobs.sqlite"), fixture.Root))
            .CollectAsync(fixture.JobId, CancellationToken.None);
        Assert.True(
            evidence.Outcome == AcceptanceEvidenceOutcome.Passed,
            string.Join(", ", evidence.Checks.Where(check => !check.Passed).Select(check => check.Code)));
        AcceptanceArtifactEvidence finalEvidence = Assert.Single(
            evidence.Artifacts,
            artifact => artifact.ArtifactType == "final-mp4");
        Assert.Equal(final.Sha256, finalEvidence.ActualSha256);
        Assert.Equal(finalBytes.LongLength, finalEvidence.ActualSizeBytes);
    }

    [MediaAcceptanceFact]
    public async Task CorruptTelegramVideoFailsBeforeDelivery()
    {
        string source = Path.Combine(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")!, "corrupt.mp4");
        await using Fixture fixture = await Fixture.CreateAsync([source], "python");
        await fixture.SendTelegramInputAsync();

        for (int attemptNumber = 0; attemptNumber < 3; attemptNumber++)
        {
            Assert.True(await fixture.Processor.ProcessNextAsync(
                "acceptance-worker", TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), 3, CancellationToken.None));
        }

        JobCreationRecord failed = Assert.IsType<JobCreationRecord>(await fixture.State.GetAsync(fixture.JobId, CancellationToken.None));
        StageAttemptRecord? attempt = await fixture.Attempts.GetLatestAsync(
            fixture.JobId, failed.Progress.Stage, CancellationToken.None);
        Assert.True(failed.Progress.Status == JobStatus.Failed,
            $"stage={failed.Progress.Stage}; error={attempt?.ErrorCode}; message={attempt?.ErrorMessage}");
        Assert.Empty(fixture.Delivery.Files);
    }

    [Fact]
    public async Task CancelledTwoSourceIntakeCreatesNoJob()
    {
        string source = Path.GetTempFileName();
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            await using Fixture fixture = await Fixture.CreateAsync([source, source], "python");
            await fixture.SendMediaAsync(0, 10);
            await fixture.SendMediaAsync(1, 20);
            await fixture.SendTextAsync("/cancel", 30);

            Assert.Equal(0, fixture.JobSignal.PublishCount);
            Assert.Null(await fixture.IntakeStore.GetOpenAsync(123456789, 123456789, CancellationToken.None));
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public async Task DuplicateSourceUpdateAndDoneCreateOneJob()
    {
        string source = Path.GetTempFileName();
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            await using Fixture fixture = await Fixture.CreateAsync([source], "python");
            await fixture.SendMediaAsync(0, 10);
            await fixture.SendMediaAsync(0, 10);
            await fixture.SendTextAsync("Собери ролик", 20);
            await fixture.SendTextAsync("/done", 30);
            JobId first = fixture.JobSignal.JobId;
            await fixture.SendTextAsync("/done", 31);

            Assert.False(first.IsEmpty);
            Assert.Equal(first, fixture.JobSignal.JobId);
            Assert.Equal(1, fixture.JobSignal.PublishCount);
            JobCreationRecord job = Assert.IsType<JobCreationRecord>(await fixture.State.GetAsync(first, CancellationToken.None));
            Assert.Single(job.Request.SourceAssetIds);
        }
        finally
        {
            File.Delete(source);
        }
    }

    private static string GetIdentifier(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()!,
        JsonValueKind.Object => element.GetProperty("value").GetGuid().ToString("N"),
        _ => throw new Xunit.Sdk.XunitException($"Expected an identifier, received {element.ValueKind}.")
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string root, IReadOnlyList<string> sources, string? whisperPython, string connectionString)
        {
            Root = root;
            Sources = sources;
            ConnectionString = connectionString;
            Runner = new RecordingProcessRunner();
            Probe = new FfprobeMediaProbe(Runner, "ffprobe");
            Decode = new FfmpegDecodeVerifier(Runner, "ffmpeg");
            Artifacts = new SqliteArtifactStore(connectionString);
            State = new SqliteJobStateStore(connectionString);
            Queue = new SqliteJobWorkQueue(connectionString);
            Attempts = new SqliteStageAttemptStore(connectionString);
            PlanRevisions = new SqliteEditPlanRevisionStore(connectionString);
            PlanningAttempts = new SqlitePlanningAttemptStore(connectionString);
            Approvals = new SqlitePlanningApprovalStore(connectionString);
            Receipts = new SqliteDeliveryReceiptStore(connectionString);
            LocalStorage = new LocalArtifactStorage(root);
            Delivery = new CapturingDelivery();

            FfmpegAudioActivityDetector activity = new(Runner, "ffmpeg", TimeSpan.FromMinutes(5), 65_536);
            FfmpegSceneBoundaryDetector scenes = new(Runner, "ffmpeg", TimeSpan.FromMinutes(5), 65_536);
            IWhisperTranscriber whisper = whisperPython is null
                ? new DeterministicTranscriber()
                : new WhisperProcessTranscriber(Runner, whisperPython, FindWorkerPath(), TimeSpan.FromMinutes(10), 65_536);
            AnalysisService analysisService = new(activity, whisper, scenes);
            AnalysisStageExecutor analysis = new(analysisService, new AnalysisArtifactPublisher(LocalStorage, Artifacts), Artifacts, root);

            EditPlanPlanner planner = new(
                new DeterministicPlanProvider(),
                new PlanningCostPolicy(new PlanningCostPolicyOptions(0.05m)),
                PlanRevisions,
                PlanningAttempts,
                Approvals);
            PlanningStageExecutor planning = new(planner, Artifacts, root, 0.05m);

            FfmpegMezzanineBuilder mezzanine = new(Runner, Probe, Decode, "ffmpeg", new PermissiveBudget());
            PreparationStageExecutor preparation = new(
                Artifacts, Probe, mezzanine, Decode, root,
                new MediaInputProfile { MaxFileBytes = 524_288_000, MaxDurationSeconds = 1800 },
                TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), 65_536, new PermissiveBudget());

            RenderHostProcessAdapter renderHost = new(Runner, "node", Path.Combine(RepositoryRoot(), "render-host", "dist", "cli.js"));
            RenderingStageExecutor rendering = new(
                PlanRevisions, Artifacts, renderHost,
                new FfmpegAudioStemBuilder(Runner, "ffmpeg"),
                new FfmpegRenderOutputNormalizer(Runner, "ffmpeg", TimeSpan.FromMinutes(10), 65_536),
                Probe, root,
                TimeSpan.FromMinutes(30), 65_536, 50_000_000, 48_000, "stereo", -16, -1,
                new OutputEncodingProfile(4_000_000, 128_000, 2_097_152), new PermissiveBudget());

            OutputQualityOptionsProfile qualityProfile = new(1080, 1920, 3, true, "yuv420p", 50_000_000);
            SqliteCritiqueAttemptStore critiqueAttempts = new(connectionString);
            VerificationStageExecutor verification = new(
                PlanRevisions, Artifacts,
                new OutputQualityAssurance(
                    Probe,
                    Decode,
                    TimeSpan.FromMinutes(1),
                    65_536,
                    new FfmpegOutputAudioQualityAnalyzer(Runner, "ffmpeg")),
                root,
                qualityProfile);
            CritiqueStageExecutor critique = new(
                PlanRevisions,
                Artifacts,
                new FfmpegRenderedMediaObserver(Runner, "ffmpeg", TimeSpan.FromMinutes(1), 65_536, 200),
                root,
                2,
                attemptStore: critiqueAttempts);
            PackagingStageExecutor packaging = new(
                Artifacts,
                root,
                50_000_000,
                new PermissiveBudget(),
                null,
                PlanRevisions,
                null,
                null,
                0,
                critiqueAttemptStore: critiqueAttempts);
            DeliveryExecutor = new DeliveryStageExecutor(Artifacts, Delivery, Receipts, root, 123456789, PlanRevisions);
            ProductionStageExecutor stages = new(preparation, analysis, planning, rendering, critique, verification, packaging, DeliveryExecutor);
            Processor = new SequentialJobProcessor(Queue, State, Attempts, stages);
            JobSignal = new CapturingJobSignal();
            IntakeStore = new SqliteTelegramIntakeStore(connectionString);
            Handler = CreateHandler(IntakeStore);
        }

        public string Root { get; }
        public IReadOnlyList<string> Sources { get; }
        public string ConnectionString { get; }
        public JobId JobId { get; private set; }
        public RecordingProcessRunner Runner { get; }
        public IMediaProbe Probe { get; }
        public IMediaDecodeVerifier Decode { get; }
        public SqliteArtifactStore Artifacts { get; }
        public SqliteJobStateStore State { get; }
        public SqliteJobWorkQueue Queue { get; }
        public SqliteStageAttemptStore Attempts { get; }
        public SqliteEditPlanRevisionStore PlanRevisions { get; }
        public SqlitePlanningAttemptStore PlanningAttempts { get; }
        public SqlitePlanningApprovalStore Approvals { get; }
        public SqliteDeliveryReceiptStore Receipts { get; }
        public LocalArtifactStorage LocalStorage { get; }
        public CapturingDelivery Delivery { get; }
        public DeliveryStageExecutor DeliveryExecutor { get; }
        public SequentialJobProcessor Processor { get; }
        public TelegramUpdateHandler Handler { get; private set; }
        public SqliteTelegramIntakeStore IntakeStore { get; private set; }
        public CapturingJobSignal JobSignal { get; }

        public async Task<long> CountDeliveryReceiptsAsync()
        {
            await using SqliteConnection connection = new(ConnectionString);
            await connection.OpenAsync();
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM delivery_receipts WHERE job_id = $jobId AND status = 'succeeded';";
            command.Parameters.AddWithValue("$jobId", JobId.ToString());
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public static async Task<Fixture> CreateAsync(IReadOnlyList<string> sources, string? whisperPython)
        {
            string root = Path.Combine(Path.GetTempPath(), $"video-factory-acceptance-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            string database = Path.Combine(root, "jobs.sqlite");
            string connectionString = $"Data Source={database};Cache=Shared";
            await new SqliteMigrationRunner(connectionString).InitializeAsync(CancellationToken.None);
            return new Fixture(root, sources, whisperPython, connectionString);
        }

        public async Task SendTelegramInputAsync(bool restartBeforeDone = false)
        {
            for (int index = 0; index < Sources.Count; index++)
                await SendMediaAsync(index, 10 + index * 10);
            await SendTextAsync("Сделай динамично", 70);
            await SendTextAsync("/style dynamic-viral", 80);
            Assert.Equal(0, JobSignal.PublishCount);
            if (restartBeforeDone) RestartTelegramAdapter();
            await SendTextAsync("/done", 90);
            JobId = JobSignal.JobId;
        }

        public Task SendMediaAsync(int sourceIndex, long updateId) => Handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, null,
                new TelegramMediaInput($"fixture-file-{sourceIndex}", $"fixture-unique-{sourceIndex}", new FileInfo(Sources[sourceIndex]).Length, "video/mp4", $"fixture-{sourceIndex}.mp4")) { UpdateId = updateId },
            CancellationToken.None);

        public Task SendTextAsync(string text, long updateId) => Handler.HandleAsync(
            new TelegramUpdate(123456789, 123456789, text, null) { UpdateId = updateId },
            CancellationToken.None);

        private void RestartTelegramAdapter()
        {
            IntakeStore = new SqliteTelegramIntakeStore(ConnectionString);
            Handler = CreateHandler(IntakeStore);
        }

        private TelegramUpdateHandler CreateHandler(SqliteTelegramIntakeStore intakeStore) => new(
            new TelegramOptions { AllowedUserId = 123456789 },
            new LimitsOptions { MaxInputFileBytes = 524_288_000, MaxInputDurationSeconds = 1800 },
            new FixtureDownloader(Root, Sources),
            Artifacts,
            intakeStore,
            new CapturingResponder(),
            jobSignal: JobSignal);

        public async ValueTask DisposeAsync()
        {
            if (Environment.GetEnvironmentVariable("ACCEPTANCE_RETAIN_ARTIFACTS") == "1") return;
            try { Directory.Delete(Root, true); } catch { await Task.CompletedTask; }
        }

        private static string FindWorkerPath() => Path.Combine(RepositoryRoot(), "scripts", "whisper-worker.py");

        internal static string RepositoryRoot()
        {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ai_Video_Creator.slnx")))
            {
                directory = directory.Parent;
            }

            return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
        }
    }

    private sealed class PermissiveBudget : IStorageBudget
    {
        public Task<StorageBudgetFailure?> CheckAsync(string directory, long additionalBytes, CancellationToken cancellationToken) => Task.FromResult<StorageBudgetFailure?>(null);
    }

    private sealed class RecordingProcessRunner : IProcessRunner
    {
        private readonly SystemProcessRunner inner = new();

        public ProcessStartRequest? LastRequest { get; private set; }
        public ProcessExecutionResult? LastResult { get; private set; }

        public async Task<ProcessExecutionResult> RunAsync(ProcessStartRequest request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastResult = await inner.RunAsync(request, cancellationToken);
            return LastResult;
        }
    }

    private sealed class FixtureDownloader(string root, IReadOnlyList<string> sources) : ITelegramFileDownloader
    {
        public async Task<TelegramDownloadResult> DownloadAsync(
            TelegramMediaInput input,
            string relativePath,
            long reservedBytes,
            Func<long, CancellationToken, Task<long?>> tryExpandReservation,
            CancellationToken cancellationToken)
        {
            string path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            int sourceIndex = int.Parse(input.FileId.AsSpan("fixture-file-".Length), System.Globalization.CultureInfo.InvariantCulture);
            File.Copy(sources[sourceIndex], path);
            await using FileStream stream = File.OpenRead(path);
            return new TelegramDownloadResult.Succeeded(new TelegramDownloadedFile(relativePath, Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)), stream.Length));
        }
    }

    private sealed class CapturingDelivery : IVideoDelivery
    {
        public List<byte[]> Files { get; } = [];
        public async Task<VideoDeliveryResult> SendAsync(VideoDeliveryRequest request, CancellationToken cancellationToken)
        {
            byte[] bytes = await File.ReadAllBytesAsync(request.FilePath, cancellationToken);
            Files.Add(bytes);
            return VideoDeliveryResult.Succeeded(
                $"message-{Files.Count}",
                Convert.ToHexStringLower(SHA256.HashData(bytes)),
                bytes.LongLength);
        }
    }

    private sealed class CapturingResponder : ITelegramResponder
    {
        public Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CapturingJobSignal : IJobSignal
    {
        public JobId JobId { get; private set; }
        public int PublishCount { get; private set; }

        public ValueTask PublishAsync(JobId jobId, CancellationToken cancellationToken)
        {
            JobId = jobId;
            PublishCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public async IAsyncEnumerable<JobId> ReadAllAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class DeterministicPlanProvider : IEditPlanProvider
    {
        public Task<PlanningCostEstimate> EstimateCostAsync(ProviderPlanningRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new PlanningCostEstimate(0.001m, "acceptance", "fake-v1"));

        public Task<ProviderPlanResult> CreatePlanAsync(ProviderPlanningRequest request, CancellationToken cancellationToken)
        {
            int outputStart = 0;
            ImmutableArray<ProviderVideoClip> clips = [.. request.AllowedSegments.Select(segment =>
            {
                int frames = Math.Max(1, (int)Math.Round(segment.DurationMicroseconds / 1_000_000d * 30));
                ProviderVideoClip clip = new(segment.Id, new OutputRange(outputStart, outputStart + frames), CropPreset.CenterCrop);
                outputStart += frames;
                return clip;
            })];
            ProviderPlanResponse response = new(1, 42, clips, [], 0.001m);
            return Task.FromResult<ProviderPlanResult>(new ProviderPlanResult.Succeeded(response));
        }
    }

    private sealed class DeterministicTranscriber : IWhisperTranscriber
    {
        public Task<TranscriptionResult> TranscribeAsync(
            TranscriptionRequest request,
            CancellationToken cancellationToken) => Task.FromResult(TranscriptionResult.Succeeded(
                request.DurationMicroseconds >= 20_000_000
                    ?
                    [
                        Segment("Первый проверочный фрагмент", 2_000_000, 5_000_000),
                        Segment("Второй проверочный фрагмент", 13_000_000, 16_000_000)
                    ]
                    :
                    [
                        Segment("Отдельный первый фрагмент", 2_000_000, 5_000_000),
                        Segment("Отдельный второй фрагмент", 13_000_000, Math.Min(16_000_000, request.DurationMicroseconds))
                    ]));

        private static SpeechSegment Segment(string text, long start, long end) => new(
            text,
            new MasterRange(start, end),
            [new WordTiming(text, new MasterRange(start, end))]);
    }
}

public sealed class MediaAcceptanceTheoryAttribute : TheoryAttribute
{
    public MediaAcceptanceTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")))
        {
            Skip = "Set ACCEPTANCE_MEDIA_ROOT after running scripts/Prepare-AcceptanceMedia.ps1.";
        }
    }
}

/// <summary>Включает SIGTERM-приёмку только в явно подготовленном Linux-контейнере.</summary>
public sealed class ContainerHostTheoryAttribute : TheoryAttribute
{
    /// <summary>Пропускает сценарий без опубликованного Host и изолированной тестовой среды.</summary>
    public ContainerHostTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CONTAINER_HOST_DLL")))
            Skip = "Set CONTAINER_HOST_DLL in the network-isolated linux-tests image.";
    }
}

/// <summary>Включает сквозную проверку настоящего Whisper только при подготовленных медиа и интерпретаторе.</summary>
public sealed class WhisperMediaAcceptanceFactAttribute : FactAttribute
{
    /// <summary>Отмечает отсутствие внешних предпосылок как пропуск, а не успешную подмену транскрипции.</summary>
    public WhisperMediaAcceptanceFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WHISPER_TEST_PYTHON")))
            Skip = "Set ACCEPTANCE_MEDIA_ROOT and WHISPER_TEST_PYTHON for the real Whisper delivery scenario.";
    }
}

public sealed class MediaAcceptanceFactAttribute : FactAttribute
{
    public MediaAcceptanceFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ACCEPTANCE_MEDIA_ROOT")))
        {
            Skip = "Set ACCEPTANCE_MEDIA_ROOT after running scripts/Prepare-AcceptanceMedia.ps1.";
        }
    }
}
