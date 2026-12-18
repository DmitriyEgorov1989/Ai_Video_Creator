using System.Diagnostics;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

namespace VideoFactory.VideoProduction.IntegrationTests.StyleProfiles;

public sealed class MimicMcpProcessLifetimeTests
{
    [Fact]
    public async Task DeadlineTerminatesMcpServerAndChildProcessTreeOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        string? nodePath = FindNodeExecutable();
        if (nodePath is null) return;

        string workspace = Path.Combine(Path.GetTempPath(), $"mimic-process-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        try
        {
            string videoPath = Path.Combine(workspace, "reference.mp4");
            await File.WriteAllBytesAsync(videoPath, [0]);
            string serverEntry = Path.Combine(AppContext.BaseDirectory, "StyleProfiles", "Fixtures", "dist", "index.js");
            var options = new MimicMcpAdapterOptions(
                nodePath,
                serverEntry,
                workspace,
                TimeSpan.FromSeconds(3),
                TimeSpan.FromMilliseconds(100),
                64 * 1024,
                1,
                TimeSpan.FromMinutes(10));
            using var sut = new MimicMcpReferenceStyleStructureAnalyzer(
                options,
                new SdkMimicMcpSessionFactory(options),
                verifyPackageIntegrity: false);

            ReferenceStyleStructureResult result = await sut.AnalyzeAsync(
                new ReferenceStyleStructureRequest(videoPath),
                CancellationToken.None);

            Assert.True(
                result is ReferenceStyleStructureResult.UnknownResult { ErrorCode: "analysis.mimic_unknown_result" }
                    or ReferenceStyleStructureResult.Cancelled { ErrorCode: "analysis.mimic_timeout" },
                $"Unexpected timeout result: {result}");
            string pidFile = Path.Combine(workspace, "mimic-process-pids.txt");
            Assert.True(File.Exists(pidFile), "Fake MCP server did not reach tools/list before the deadline.");
            int[] processIds = (await File.ReadAllLinesAsync(pidFile)).Select(int.Parse).ToArray();
            Assert.Equal(2, processIds.Length);
            foreach (int processId in processIds)
            {
                Assert.True(await WaitForExitAsync(processId, TimeSpan.FromSeconds(3)),
                    $"Process {processId} remained alive after MCP session disposal.");
            }
        }
        finally
        {
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    private static string? FindNodeExecutable()
    {
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate = Path.Combine(directory, "node.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private static async Task<bool> WaitForExitAsync(int processId, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using Process process = Process.GetProcessById(processId);
                if (process.HasExited) return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            await Task.Delay(50);
        }
        return false;
    }
}
