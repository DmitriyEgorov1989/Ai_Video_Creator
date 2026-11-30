using System.Diagnostics;
using System.Text.Json;

namespace VideoFactory.Bot.Tests.Acceptance;

public sealed class RealTelegramAcceptanceScriptTests
{
    [Fact]
    public async Task DryRunRecordsComparisonIdentityWithoutStartingHost()
    {
        string root = FindRepositoryRoot();
        string reportPath = Path.Combine(Path.GetTempPath(), $"acceptance-dry-run-{Guid.NewGuid():N}.json");
        string configurationPath = Path.Combine(Path.GetTempPath(), $"acceptance-config-{Guid.NewGuid():N}.env");
        try
        {
            await File.WriteAllTextAsync(configurationPath, "Telegram__BotToken=must-not-leak");
            ProcessStartInfo startInfo = new("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(Path.Combine(root, "scripts", "Run-RealTelegramAcceptance.ps1"));
            startInfo.ArgumentList.Add("-DryRun");
            startInfo.ArgumentList.Add("-CheckoutRoot");
            startInfo.ArgumentList.Add(root);
            startInfo.ArgumentList.Add("-FlowLabel");
            startInfo.ArgumentList.Add("baseline");
            startInfo.ArgumentList.Add("-EvidenceMode");
            startInfo.ArgumentList.Add("legacy-sqlite");
            startInfo.ArgumentList.Add("-ReportPath");
            startInfo.ArgumentList.Add(reportPath);
            startInfo.ArgumentList.Add("-ConfigurationEnvPath");
            startInfo.ArgumentList.Add(configurationPath);
            startInfo.ArgumentList.Add("-DataRootName");
            startInfo.ArgumentList.Add("data-comparison");

            using Process process = Process.Start(startInfo)!;
            string standardError = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            Assert.True(process.ExitCode == 0, standardError);
            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
            Assert.Equal("baseline", report.RootElement.GetProperty("flowLabel").GetString());
            Assert.Equal("legacy-sqlite", report.RootElement.GetProperty("evidenceMode").GetString());
            Assert.Equal("data-comparison", report.RootElement.GetProperty("dataRootName").GetString());
            Assert.Matches("^[0-9a-f]{40}$", report.RootElement.GetProperty("revisionCommit").GetString());
            Assert.True(report.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.DoesNotContain("must-not-leak", await File.ReadAllTextAsync(reportPath), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(reportPath);
            File.Delete(configurationPath);
        }
    }

    [Fact]
    public async Task MediaMeasurementReportsDecodeAudioAndRepeatedSourceIntervals()
    {
        string root = FindRepositoryRoot();
        string directory = Path.Combine(Path.GetTempPath(), $"comparison-media-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string mediaPath = Path.Combine(directory, "output.mp4");
            string planPath = Path.Combine(directory, "plan.json");
            string reportPath = Path.Combine(directory, "measurements.json");
            await RunAsync("ffmpeg", [
                "-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "color=c=blue:s=360x640:r=30:d=2",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=2",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", mediaPath]);
            await File.WriteAllTextAsync(planPath, """
                {"video":{"clips":[
                  {"sourceAssetId":"source-1","source":{"startMicroseconds":0,"endMicroseconds":1500000}},
                  {"sourceAssetId":"source-1","source":{"startMicroseconds":1000000,"endMicroseconds":2000000}},
                  {"mapping":{"originalAssetId":"source-2","original":{"startMicroseconds":0,"endMicroseconds":500000}}},
                  {"mapping":{"originalAssetId":"source-2","original":{"startMicroseconds":250000,"endMicroseconds":750000}}}
                ]}}
                """);

            await RunAsync("powershell.exe", [
                "-NoProfile", "-File", Path.Combine(root, "scripts", "Measure-ComparisonMedia.ps1"),
                "-InputPath", mediaPath, "-PlanPath", planPath, "-OutputPath", reportPath,
                "-CaptionsPassed", "-FocalMarkerPassed"]);

            using JsonDocument report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
            JsonElement rootElement = report.RootElement;
            Assert.True(rootElement.GetProperty("checks").GetProperty("ffprobe").GetBoolean());
            Assert.True(rootElement.GetProperty("checks").GetProperty("fullDecode").GetBoolean());
            Assert.InRange(rootElement.GetProperty("objective").GetProperty("durationMicroseconds").GetInt64(), 1_900_000, 2_100_000);
            Assert.Equal("h264", rootElement.GetProperty("objective").GetProperty("mediaProfile").GetProperty("videoCodec").GetString());
            Assert.Equal("aac", rootElement.GetProperty("objective").GetProperty("mediaProfile").GetProperty("audioCodec").GetString());
            Assert.Equal(2, rootElement.GetProperty("objective").GetProperty("repeatedSourceIntervals").GetArrayLength());
            Assert.Equal(1_000_000, rootElement.GetProperty("objective").GetProperty("repeatedSourceIntervals")[0].GetProperty("startMicroseconds").GetInt64());
            Assert.Equal(1_500_000, rootElement.GetProperty("objective").GetProperty("repeatedSourceIntervals")[0].GetProperty("endMicroseconds").GetInt64());
            Assert.True(rootElement.GetProperty("objective").GetProperty("audio").GetProperty("rmsDecibelsFullScale").GetDouble() < 0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AGENTS.md")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private static async Task RunAsync(string fileName, IReadOnlyList<string> arguments)
    {
        ProcessStartInfo startInfo = new(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        using Process process = Process.Start(startInfo)!;
        string standardOutput = await process.StandardOutput.ReadToEndAsync();
        string standardError = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{fileName} failed: {standardError}{standardOutput}");
    }
}
