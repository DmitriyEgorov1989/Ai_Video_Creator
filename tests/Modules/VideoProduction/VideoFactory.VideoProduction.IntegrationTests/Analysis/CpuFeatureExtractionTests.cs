using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Infrastructure.Analysis;
using VideoFactory.VideoProduction.Infrastructure.Processes;

namespace VideoFactory.VideoProduction.IntegrationTests.Analysis;

public sealed class CpuFeatureExtractionTests
{
    [Fact]
    public async Task RealFfmpegDistinguishesSharpStaticFromBlurredMovingVideo()
    {
        string root = Path.Combine(Path.GetTempPath(), $"cpu-quality-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var runner = new SystemProcessRunner();
            string sharp = Path.Combine(root, "sharp.mp4"), blurred = Path.Combine(root, "blurred.mp4");
            var generated = await runner.RunAsync(new("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=5:d=2",
                "-vf", "select=eq(n\\,0),loop=loop=-1:size=1:start=0,setpts=N/(5*TB)", "-t", "2", "-an", "-c:v", "libx264", sharp], TimeSpan.FromSeconds(30), 65536), CancellationToken.None);
            Assert.True(generated.IsSuccess, generated.ErrorMessage);
            generated = await runner.RunAsync(new("ffmpeg", ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x180:r=5:d=2",
                "-vf", "gblur=sigma=6", "-an", "-c:v", "libx264", blurred], TimeSpan.FromSeconds(30), 65536), CancellationToken.None);
            Assert.True(generated.IsSuccess, generated.ErrorMessage);
            IAnalysisFeatureExtractor extractor = new FfmpegAnalysisFeatureExtractor(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576);
            var sharpMetrics = await extractor.ExtractAsync(new(sharp, new MasterRange(0, 2_000_000)), CancellationToken.None);
            var blurredMetrics = await extractor.ExtractAsync(new(blurred, new MasterRange(0, 2_000_000)), CancellationToken.None);
            Assert.True(sharpMetrics.TechnicalValidity);
            Assert.True(blurredMetrics.TechnicalValidity);
            Assert.True(sharpMetrics.Sharpness > blurredMetrics.Sharpness, $"Sharp={sharpMetrics.Sharpness}; blurred={blurredMetrics.Sharpness}");
            Assert.InRange(sharpMetrics.Motion, 0m, 0.01m);
        }
        finally { Directory.Delete(root, true); }
    }
}
