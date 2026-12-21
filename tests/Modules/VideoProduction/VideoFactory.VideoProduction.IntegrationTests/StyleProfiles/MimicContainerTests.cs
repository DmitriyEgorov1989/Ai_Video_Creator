using System.Diagnostics;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Media;
using VideoFactory.VideoProduction.Infrastructure.Processes;

namespace VideoFactory.VideoProduction.IntegrationTests.StyleProfiles;

public sealed class MimicContainerTests
{
    [Fact]
    public async Task PinnedRuntimeAnalyzesSyntheticVideoWithoutNetwork()
    {
        if (Environment.GetEnvironmentVariable("MIMIC_CONTAINER_TEST") != "1") return;
        string workspace = Path.Combine(Path.GetTempPath(), $"mimic-container-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        try
        {
            string video = Path.Combine(workspace, "reference.mp4");
            ProcessStartInfo start = new("ffmpeg") { UseShellExecute = false };
            foreach (string argument in new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i",
                "color=c=blue:s=360x640:r=30", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", video })
                start.ArgumentList.Add(argument);
            using Process process = Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(0, process.ExitCode);
            using var analyzer = new MimicMcpReferenceStyleStructureAnalyzer(new(
                "/usr/local/bin/node", "/opt/video-factory/mimic-runtime/node_modules/mimic-reels-mcp/dist/index.js",
                workspace, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5), 65536, 1, TimeSpan.FromMinutes(10)),
                new FfprobeMediaProbe(new SystemProcessRunner(), "ffprobe"));

            ReferenceStyleStructureResult result = await analyzer.AnalyzeAsync(new(video), CancellationToken.None);

            Assert.True(result is ReferenceStyleStructureResult.Succeeded, $"Unexpected result: {result}");
            var success = (ReferenceStyleStructureResult.Succeeded)result;
            Assert.Equal(3_000, success.Analysis.Metadata.DurationMilliseconds);
            Assert.Single(success.Analysis.Shots);
            Assert.Equal("0.4.0", success.Provenance.AnalyzerVersion);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }
}
