using System.Security.Cryptography;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Analysis;
using VideoFactory.VideoProduction.Infrastructure.Media;
using VideoFactory.VideoProduction.Infrastructure.Processes;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

namespace VideoFactory.VideoProduction.IntegrationTests.StyleProfiles;

public sealed class LocalStyleReferenceAnalyzerTests
{
    [Fact]
    public async Task CaptionRefreshExtractsFramesWithoutCallingAudioAnalysis()
    {
        string root = Path.Combine(Path.GetTempPath(), $"caption-frames-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "source.mp4");
            var runner = new SystemProcessRunner();
            var generated = await runner.RunAsync(new ProcessStartRequest("ffmpeg",
                ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=black:s=360x640:r=30:d=1",
                 "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo", "-t", "1", "-c:v", "libx264", "-c:a", "aac", path],
                TimeSpan.FromSeconds(30), 65536), CancellationToken.None);
            Assert.True(generated.IsSuccess);
            var analyzer = new LocalStyleReferenceAnalyzer(new FfprobeMediaProbe(runner, "ffprobe"),
                new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 65536), runner,
                "ffmpeg", TimeSpan.FromSeconds(30), 65536, audioQualityAnalyzer: new ForbiddenAudioAnalysis());
            string hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));

            var result = Assert.IsType<StyleReferenceAnalysisResult.Succeeded>(await analyzer.AnalyzeAsync(
                new(path, hash, root, "frames", VisualFramesOnly: true), CancellationToken.None));

            Assert.NotEmpty(result.Analysis.Frames);
            Assert.Equal(StyleMetricStatus.Unknown, result.Analysis.Speech.WordsPerMinute.Status);
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class ForbiddenAudioAnalysis : IOutputAudioQualityAnalyzer
    {
        public Task<OutputAudioQualityResult> AnalyzeAsync(OutputAudioQualityRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Caption refresh must not analyze audio.");
    }

    [Fact]
    public async Task SyntheticHardCutsProduceExpectedShotCountCutsPerMinuteAndOpeningDuration()
    {
        string root = Path.Combine(Path.GetTempPath(), $"style-reference-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string videoPath = Path.Combine(root, "hard-cuts.mp4");
        var runner = new SystemProcessRunner();

        try
        {
            ProcessExecutionResult generated = await runner.RunAsync(
                new ProcessStartRequest(
                    "ffmpeg",
                    [
                        "-v", "error", "-nostdin", "-y",
                        "-f", "lavfi", "-i", "color=c=red:s=360x640:r=24:d=1",
                        "-f", "lavfi", "-i", "color=c=yellow:s=360x640:r=24:d=1",
                        "-f", "lavfi", "-i", "color=c=blue:s=360x640:r=24:d=1",
                        "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]",
                        "-map", "[v]", "-c:v", "libx264", "-pix_fmt", "yuv420p", videoPath
                    ],
                    TimeSpan.FromSeconds(30),
                    1_048_576),
                CancellationToken.None);
            Assert.True(generated.IsSuccess, generated.ErrorMessage ?? generated.StandardError);

            IMediaProbe probe = new FfprobeMediaProbe(runner, "ffprobe");
            MediaProbeResult probed = await probe.ProbeAsync(
                new ProbeRequest(videoPath, TimeSpan.FromSeconds(30), 1_048_576),
                CancellationToken.None);
            Assert.True(probed.IsSuccess, probed.ErrorMessage);

            IMediaDecodeVerifier verifier = new FfmpegDecodeVerifier(runner, "ffmpeg");
            MediaDecodeResult decoded = await verifier.VerifyAsync(
                new MediaDecodeRequest(videoPath, TimeSpan.FromSeconds(30), 1_048_576),
                CancellationToken.None);
            Assert.True(decoded.IsSuccess, decoded.ErrorMessage);

            string referenceSha256;
            await using (FileStream stream = File.OpenRead(videoPath))
                referenceSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));

            IStyleReferenceAnalyzer analyzer = new LocalStyleReferenceAnalyzer(
                probe,
                new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
                runner,
                "ffmpeg",
                TimeSpan.FromSeconds(30),
                1_048_576,
                cvAnalyzer: new PythonStyleReferenceCvAnalyzer(
                    runner,
                    "ffmpeg",
                    Environment.GetEnvironmentVariable("WHISPER_TEST_PYTHON") ?? "python",
                    Path.Combine(AppContext.BaseDirectory, "style-reference-cv-worker.py"),
                    TimeSpan.FromSeconds(30),
                    1_048_576));

            string frameOutputDirectory = Path.Combine(root, "frames");

            StyleReferenceAnalysisResult result = await analyzer.AnalyzeAsync(
                new StyleReferenceAnalysisRequest(videoPath, referenceSha256, root, "frames"),
                CancellationToken.None);

            var succeeded = Assert.IsType<StyleReferenceAnalysisResult.Succeeded>(result);
            Assert.Equal(3m, succeeded.Analysis.Pacing.ShotCount.Value);
            Assert.Equal(40m, succeeded.Analysis.Pacing.CutsPerMinute.Value);
            Assert.InRange(
                succeeded.Analysis.Pacing.OpeningShotDurationMilliseconds.Value!.Value,
                958m,
                1_042m);
            Assert.Equal(0m, succeeded.Analysis.Speech.SpeechRatioFraction.Value);
            Assert.Equal(0m, succeeded.Analysis.Speech.WordsPerMinute.Value);
            Assert.Equal(StyleMetricStatus.Unknown, succeeded.Analysis.Speech.MedianPauseDurationMilliseconds.Status);
            Assert.Equal(StyleMetricStatus.Unknown, succeeded.Analysis.Audio.TargetLoudnessLufs.Status);
            Assert.Equal(StyleMetricStatus.Unknown, succeeded.Analysis.Audio.MaximumTruePeakDbtp.Status);
            Assert.Equal(PaletteStyle.Vibrant, succeeded.Analysis.Visual.Palette.Value);
            Assert.Equal(ExposureStyle.Balanced, succeeded.Analysis.Visual.Exposure.Value);
            Assert.NotEqual(MotionLevel.Unknown, succeeded.Analysis.Visual.Motion.Value);
            Assert.Equal(CaptionLayout.None, succeeded.Analysis.Captions.Layout.Value);
            Assert.Equal(TransitionKind.Cut, succeeded.Analysis.Transitions.DominantKind.Value);
            Assert.Contains(
                succeeded.Analysis.Provenance,
                item => item.AnalyzerId == "python-style-reference-cv" && item.ReferenceSha256 == referenceSha256);
            Assert.Contains(succeeded.Analysis.Provenance, item => item.AnalyzerId == "ffmpeg");
            Assert.Contains(succeeded.Analysis.Provenance, item => item.AnalyzerId == "ffprobe");
            Assert.InRange(succeeded.Analysis.Frames.Length, 1, 5);
            StyleReferenceAnalysisResult repeated = await analyzer.AnalyzeAsync(
                new StyleReferenceAnalysisRequest(videoPath, referenceSha256, root, "frames"),
                CancellationToken.None);
            var repeatedSuccess = Assert.IsType<StyleReferenceAnalysisResult.Succeeded>(repeated);
            Assert.Equal(
                succeeded.Analysis.Frames.Select(frame => frame.Sha256),
                repeatedSuccess.Analysis.Frames.Select(frame => frame.Sha256));
            Assert.Contains(succeeded.Analysis.Frames, frame => frame.Purpose == StyleReferenceFramePurpose.Opening);
            Assert.Contains(succeeded.Analysis.Frames, frame => frame.Purpose == StyleReferenceFramePurpose.Transition);
            foreach (StyleReferenceFrame frame in succeeded.Analysis.Frames)
            {
                Assert.Equal(Path.GetFileName(frame.RelativePath), frame.RelativePath);
                Assert.DoesNotContain("..", frame.RelativePath, StringComparison.Ordinal);
                Assert.Equal(360, frame.WidthPixels);
                Assert.Equal(640, frame.HeightPixels);
                string framePath = Path.Combine(frameOutputDirectory, frame.RelativePath);
                Assert.True(File.Exists(framePath));
                await using FileStream stream = File.OpenRead(framePath);
                Assert.Equal(frame.Sha256, Convert.ToHexStringLower(await SHA256.HashDataAsync(stream)));
            }
            Assert.Empty(Directory.GetFiles(frameOutputDirectory, "*.tmp", SearchOption.TopDirectoryOnly));
            Assert.Empty(Directory.GetDirectories(root, "*.tmp", SearchOption.TopDirectoryOnly));

            IStyleReferenceAnalyzer failingAnalyzer = new LocalStyleReferenceAnalyzer(
                probe,
                new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
                runner,
                "ffmpeg",
                TimeSpan.FromSeconds(30),
                1_048_576,
                cvAnalyzer: new FailingCvAnalyzer());
            StyleReferenceAnalysisResult failed = await failingAnalyzer.AnalyzeAsync(
                new StyleReferenceAnalysisRequest(videoPath, referenceSha256, root, "failed-frames"),
                CancellationToken.None);
            Assert.IsType<StyleReferenceAnalysisResult.Failed>(failed);
            Assert.False(Directory.Exists(Path.Combine(root, "failed-frames")));

            string silentVideoPath = Path.Combine(root, "silent-audio.mp4");
            ProcessExecutionResult silentVideo = await runner.RunAsync(
                new ProcessStartRequest(
                    "ffmpeg",
                    [
                        "-v", "error", "-nostdin", "-y", "-i", videoPath,
                        "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                        "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac",
                        "-shortest", silentVideoPath
                    ],
                    TimeSpan.FromSeconds(30),
                    1_048_576),
                CancellationToken.None);
            Assert.True(silentVideo.IsSuccess, silentVideo.ErrorMessage ?? silentVideo.StandardError);
            MediaDecodeResult silentDecoded = await verifier.VerifyAsync(
                new MediaDecodeRequest(silentVideoPath, TimeSpan.FromSeconds(30), 1_048_576),
                CancellationToken.None);
            Assert.True(silentDecoded.IsSuccess, silentDecoded.ErrorMessage);
            await using FileStream silentStream = File.OpenRead(silentVideoPath);
            string silentSha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(silentStream));
            IStyleReferenceAnalyzer silentAnalyzer = new LocalStyleReferenceAnalyzer(
                probe,
                new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
                runner,
                "ffmpeg",
                TimeSpan.FromSeconds(30),
                1_048_576,
                new FfmpegAudioActivityDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
                audioQualityAnalyzer: new FfmpegOutputAudioQualityAnalyzer(runner, "ffmpeg"));

            StyleReferenceAnalysisResult silentResult = await silentAnalyzer.AnalyzeAsync(
                new StyleReferenceAnalysisRequest(silentVideoPath, silentSha256),
                CancellationToken.None);

            var silentSucceeded = Assert.IsType<StyleReferenceAnalysisResult.Succeeded>(silentResult);
            Assert.Equal(0m, silentSucceeded.Analysis.Speech.SpeechRatioFraction.Value);
            Assert.Equal(0m, silentSucceeded.Analysis.Speech.WordsPerMinute.Value);
            Assert.InRange(
                silentSucceeded.Analysis.Speech.MedianPauseDurationMilliseconds.Value!.Value,
                2_950m,
                3_050m);
            Assert.Equal(StyleMetricStatus.Unknown, silentSucceeded.Analysis.Audio.TargetLoudnessLufs.Status);
            Assert.Equal(StyleMetricStatus.Unknown, silentSucceeded.Analysis.Audio.MaximumTruePeakDbtp.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task PreCancelledAnalysisReturnsTypedCancellationWithoutPublishingFrames()
    {
        string outputDirectory = Path.Combine(Path.GetTempPath(), $"cancelled-style-{Guid.NewGuid():N}");
        var runner = new SystemProcessRunner();
        IStyleReferenceAnalyzer analyzer = new LocalStyleReferenceAnalyzer(
            new FfprobeMediaProbe(runner, "ffprobe"),
            new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
            runner,
            "ffmpeg",
            TimeSpan.FromSeconds(30),
            1_048_576);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        StyleReferenceAnalysisResult result = await analyzer.AnalyzeAsync(
            new StyleReferenceAnalysisRequest(
                Path.Combine(outputDirectory, "missing.mp4"),
                new string('0', 64),
                Path.GetDirectoryName(outputDirectory),
                Path.GetFileName(outputDirectory)),
            cancellation.Token);

        Assert.IsType<StyleReferenceAnalysisResult.Cancelled>(result);
        Assert.False(Directory.Exists(outputDirectory));
    }

    [Fact]
    public async Task CorruptReferenceReturnsTypedFailureWithoutPublishingFrames()
    {
        string root = Path.Combine(Path.GetTempPath(), $"failed-style-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string corruptPath = Path.Combine(root, "corrupt.mp4");
        await File.WriteAllTextAsync(corruptPath, "not media");
        var runner = new SystemProcessRunner();
        IStyleReferenceAnalyzer analyzer = new LocalStyleReferenceAnalyzer(
            new FfprobeMediaProbe(runner, "ffprobe"),
            new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
            runner,
            "ffmpeg",
            TimeSpan.FromSeconds(30),
            1_048_576);

        try
        {
            StyleReferenceAnalysisResult result = await analyzer.AnalyzeAsync(
                new StyleReferenceAnalysisRequest(
                    corruptPath,
                    new string('0', 64),
                    root,
                    "frames"),
                CancellationToken.None);

            Assert.IsType<StyleReferenceAnalysisResult.Failed>(result);
            Assert.False(Directory.Exists(Path.Combine(root, "frames")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TraversingFrameDirectoryIsRejectedBeforeExternalAnalysis()
    {
        var runner = new SystemProcessRunner();
        IStyleReferenceAnalyzer analyzer = new LocalStyleReferenceAnalyzer(
            new FfprobeMediaProbe(runner, "ffprobe"),
            new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576),
            runner,
            "ffmpeg",
            TimeSpan.FromSeconds(30),
            1_048_576);

        StyleReferenceAnalysisResult result = await analyzer.AnalyzeAsync(
            new StyleReferenceAnalysisRequest(
                "missing.mp4",
                new string('0', 64),
                Path.GetTempPath(),
                Path.Combine("..", "outside")),
            CancellationToken.None);

        var failed = Assert.IsType<StyleReferenceAnalysisResult.Failed>(result);
        Assert.Equal("analysis.frame_path_invalid", failed.ErrorCode);
    }

    private sealed class FailingCvAnalyzer : IStyleReferenceCvAnalyzer
    {
        public Task<StyleReferenceCvResult> AnalyzeAsync(
            StyleReferenceCvRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult<StyleReferenceCvResult>(
                new StyleReferenceCvResult.Failed("analysis.style_cv_test_failure", "Expected CV failure."));
    }
}
