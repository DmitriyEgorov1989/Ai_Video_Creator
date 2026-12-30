using System.Security.Cryptography;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.VideoProduction.IntegrationTests.Ai;

public sealed class CodexProcessSessionTests
{
    [Fact]
    public async Task ConfiguredProxyReachesChildWithoutForwardingOtherCredentials()
    {
        string root = Directory.CreateTempSubdirectory("codex-proxy-test-").FullName;
        try
        {
            var proxy = new Dictionary<string, string>
            {
                ["HTTPS_PROXY"] = "http://test-user:test-password@127.0.0.1:12345",
                ["HTTP_PROXY"] = "http://127.0.0.1:12346",
                ["NO_PROXY"] = "localhost,127.0.0.1",
                ["OPENAI_API_KEY"] = "must-not-be-forwarded",
                ["ACCESS_TOKEN"] = "must-not-replace-authorized-token"
            };
            var reply = await new CodexAppServerProvider(Factory(root, proxy)).ExecuteAsync(Request(), "test-proxy-environment", CancellationToken.None);
            Assert.True(reply.IsSuccess, reply.Failure?.Code);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("test-stdout-flood")]
    [InlineData("test-stderr-flood")]
    [InlineData("test-deadline")]
    public async Task OutputLimitsAndDeadlineStopProcessAndRemoveTemporaryFiles(string model)
    {
        string root = Directory.CreateTempSubdirectory("codex-limit-test-").FullName;
        try
        {
            var execution = new CodexAppServerProvider(Factory(root), TimeSpan.FromSeconds(model == "test-deadline" ? 2 : 20))
                .ExecuteAsync(Request(), model, CancellationToken.None);
            var reply = await execution.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal(AiFailureKind.UnknownOutcome, reply.Failure?.Kind);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CancellationKillsChildTreeAndReturnsUnknownOutcome()
    {
        string root = Directory.CreateTempSubdirectory("codex-cancel-test-").FullName;
        int? childId = null;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<AiReply>? execution = null;
        try
        {
            execution = new CodexAppServerProvider(Factory(root)).ExecuteAsync(Request(), "test-hang", cancellation.Token);
            using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (childId is null)
            {
                var marker = Directory.EnumerateFiles(root, "child.pid", SearchOption.AllDirectories).SingleOrDefault();
                if (marker is not null && int.TryParse(await File.ReadAllTextAsync(marker), out int id)) childId = id;
                else await Task.Delay(20, readiness.Token);
            }
            await cancellation.CancelAsync();
            var reply = await execution.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AiFailureKind.UnknownOutcome, reply.Failure?.Kind);
            Assert.Empty(Directory.GetFileSystemEntries(root));
            try
            {
                using var child = System.Diagnostics.Process.GetProcessById(childId.Value);
                Assert.True(child.HasExited);
            }
            catch (ArgumentException) { }
        }
        finally
        {
            // Ошибка чтения маркера тоже должна остановить сервер до удаления его каталога.
            await cancellation.CancelAsync();
            if (execution is not null) await execution.WaitAsync(TimeSpan.FromSeconds(8));
            if (childId is { } id)
                try { using var child = System.Diagnostics.Process.GetProcessById(id); if (!child.HasExited) child.Kill(true); }
                catch (ArgumentException) { }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RealChildReceivesOnlyStagedImagesAndPrivateEnvironmentAndIsCleanedUp()
    {
        string root = Directory.CreateTempSubdirectory("codex-transport-test-").FullName;
        string? originalSentinel = Environment.GetEnvironmentVariable("VF_CODEX_PARENT_SENTINEL");
        Environment.SetEnvironmentVariable("VF_CODEX_PARENT_SENTINEL", "synthetic-parent-value");
        try
        {
            var factory = Factory(root);
            IAiProvider provider = new CodexAppServerProvider(factory);
            var result = await provider.ExecuteAsync(Request(), "test-success", CancellationToken.None);
            Assert.True(result.IsSuccess, result.Failure?.Code);
            Assert.Equal("{\"ok\":true}", result.Json);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("VF_CODEX_PARENT_SENTINEL", originalSentinel);
            Directory.Delete(root, true);
        }
    }

    private static CodexProcessSessionFactory Factory(string root, IReadOnlyDictionary<string, string>? proxy = null)
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "VideoFactory.VideoProduction.ProcessRunnerFake" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(executable)));
        return new(executable, hash, root, _ => Task.FromResult<string?>("synthetic-access-token"), proxy);
    }

    private static AiRequest Request()
    {
        byte[] image = [0xff, 0xd8, 0xff, 0xe0, 0xff, 0xd9];
        return new("transport-test", "Return JSON only.", "synthetic input", "{\"type\":\"object\"}",
            [new("frame-1", image, Convert.ToHexStringLower(SHA256.HashData(image)))], 128, 0);
    }
}
