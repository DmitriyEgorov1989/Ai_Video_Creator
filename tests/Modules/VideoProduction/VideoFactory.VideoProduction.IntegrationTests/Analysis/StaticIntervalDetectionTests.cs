using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Infrastructure.Analysis;
using VideoFactory.VideoProduction.Infrastructure.Processes;

namespace VideoFactory.VideoProduction.IntegrationTests.Analysis;

public sealed class StaticIntervalDetectionTests
{
    [Fact]
    public async Task DetectsStaticIntervalsBeforeAndAfterMovementIncludingEndOfFile()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"static-detection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "source.mp4");
            var runner = new SystemProcessRunner();
            var generated = await runner.RunAsync(new ProcessStartRequest("ffmpeg",
                ["-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=c=red:s=320x180:r=30:d=8",
                 "-f", "lavfi", "-i", "testsrc2=s=320x180:r=30:d=2", "-f", "lavfi", "-i", "color=c=blue:s=320x180:r=30:d=6",
                 "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0[v]", "-map", "[v]", "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", path],
                TimeSpan.FromSeconds(30), 65536), CancellationToken.None);
            Assert.True(generated.IsSuccess, generated.StandardError);
            ISceneBoundaryDetector detector = new FfmpegSceneBoundaryDetector(runner, "ffmpeg", TimeSpan.FromSeconds(30), 1_048_576);
            var result = await detector.DetectAsync(new(path, 16_000_000), CancellationToken.None);
            Assert.True(result.IsSuccess, result.ErrorMessage);
            Assert.NotNull(result.StaticIntervals);
            Assert.Equal(2, result.StaticIntervals.Count);
            Assert.InRange(result.StaticIntervals[0].StartMicroseconds, 0, 34_000);
            Assert.InRange(result.StaticIntervals[0].EndMicroseconds, 7_966_000, 8_034_000);
            Assert.InRange(result.StaticIntervals[1].StartMicroseconds, 9_966_000, 10_034_000);
            Assert.Equal(16_000_000, result.StaticIntervals[1].EndMicroseconds);
        }
        finally { Directory.Delete(directory, true); }
    }
}
