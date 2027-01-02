using VideoFactory.Bot;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Text.Json.Nodes;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.Bot.Tests;

public sealed class StartupCommandTests
{
    [Fact]
    public async Task CodexRelayCarriesOneBoundedMessageOverChildStdio()
    {
        string root = Directory.CreateTempSubdirectory("codex-relay-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var http = new HttpClient();
        using var auth = new VideoFactory.VideoProduction.Infrastructure.Ai.Codex.ChatGptAuthorization(http, root);
        Task server = VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthChannel.RunServerAsync(root, auth, stop.Token);
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { typeof(VideoFactoryHost).Assembly.Location, "codex-auth-relay", "--Codex:SessionDirectory=" + root })
            start.ArgumentList.Add(argument);
        using var process = new System.Diagnostics.Process { StartInfo = start };
        try
        {
            process.Start();
            Task<string> errors = process.StandardError.ReadToEndAsync(stop.Token);
            await VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthChannel.WriteAsync(process.StandardInput.BaseStream,
                new VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthRequest("status"), stop.Token);
            process.StandardInput.Close();
            var response = await VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthChannel
                .ReadAsync<VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthResponse>(process.StandardOutput.BaseStream, stop.Token);
            Assert.Equal(VideoFactory.VideoProduction.Application.Ai.ChatGptSessionState.LoginRequired, response.Status!.State);
            await process.WaitForExitAsync(stop.Token);
            Assert.Equal(0, process.ExitCode);
            Assert.Empty(await errors);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await stop.CancelAsync(); await server; Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task CodexAuthHostStartsWithoutApiKeyOrTelegramAndStopsOnCancellation()
    {
        string root = Directory.CreateTempSubdirectory("codex-auth-host-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<int> host = VideoFactoryHost.RunAsync(["codex-auth-host", "--Codex:SessionDirectory=" + root], stop.Token);
        try
        {
            var status = await VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthChannel.SendAsync(root, new("status"), stop.Token);
            Assert.Equal(VideoFactory.VideoProduction.Application.Ai.ChatGptSessionState.LoginRequired, status.Status!.State);
        }
        finally { await stop.CancelAsync(); await host; Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("codex-login", "--token=forbidden")]
    [InlineData("codex-status", "--container=bad/name")]
    [InlineData("codex-logout", "--operation-key=untrusted")]
    [InlineData("codex-auth-relay", "--container=recursive")]
    public async Task CodexCommandsRejectUnknownAndUnsafeArguments(string command, string argument) =>
        Assert.Equal(2, await VideoFactoryHost.RunAsync([command, argument]));

    [Fact]
    public async Task CodexStatusAndLogoutOperateOnLiveHostWithoutTelegramConfiguration()
    {
        string root = Directory.CreateTempSubdirectory("codex-host-cli-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var http = new HttpClient();
        using var auth = new VideoFactory.VideoProduction.Infrastructure.Ai.Codex.ChatGptAuthorization(http, root);
        Task server = VideoFactory.VideoProduction.Infrastructure.Ai.Codex.CodexAuthChannel.RunServerAsync(root, auth, stop.Token);
        try
        {
            Assert.Equal(0, await VideoFactoryHost.RunAsync(["codex-status", "--Codex:SessionDirectory=" + root], stop.Token));
            Assert.Equal(0, await VideoFactoryHost.RunAsync(["codex-logout", "--Codex:SessionDirectory=" + root], stop.Token));
        }
        finally { await stop.CancelAsync(); await server; Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ProfileApprovalRejectsMissingDuplicateAndUnknownArguments()
    {
        string[] required = ["style-profile-approve", $"--revision={Guid.NewGuid()}", $"--session={Guid.NewGuid()}",
            "--appearance=appearance.json", "--preview=preview.mp4"];
        Assert.Equal(2, await VideoFactoryHost.RunAsync(["style-profile-approve"]));
        Assert.Equal(2, await VideoFactoryHost.RunAsync([.. required, "--appearance=duplicate.json"]));
        Assert.Equal(2, await VideoFactoryHost.RunAsync([.. required, "--force"]));
        Assert.Equal(2, await VideoFactoryHost.RunAsync([.. required, "--session=invalid"]));
    }

    [Theory]
    [InlineData("style-profile-refresh")]
    [InlineData("style-profile-approve")]
    public async Task ProfileRefreshRequiresExistingStorageWithoutStartingTelegram(string command)
    {
        string root = Path.Combine(Path.GetTempPath(), $"profile-refresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            string[] approval = command == "style-profile-approve" ? ["--appearance=appearance.json", "--preview=preview.mp4"] : [];
            int code = await VideoFactoryHost.RunAsync([command, $"--revision={Guid.NewGuid()}",
                $"--session={Guid.NewGuid()}", .. approval, $"--Paths:WorkspaceRoot={root}", "--Storage:DataRoot=data"]);
            Assert.Equal(1, code);
            Assert.False(Directory.Exists(Path.Combine(root, "data")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("render-resume")]
    [InlineData("critique-resume")]
    public async Task RenderResumeRequiresExistingStorageWithoutStartingTelegram(string command)
    {
        string root = Path.Combine(Path.GetTempPath(), $"render-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            int code = await VideoFactoryHost.RunAsync([command, $"--job={Guid.NewGuid()}",
                $"--failed-attempt={Guid.NewGuid()}", $"--Paths:WorkspaceRoot={root}", "--Storage:DataRoot=data"]);
            Assert.Equal(1, code);
            Assert.False(Directory.Exists(Path.Combine(root, "data")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("render-resume")]
    [InlineData("critique-resume")]
    public async Task RenderResumeRejectsMissingInvalidDuplicateAndUnknownArguments(string command)
    {
        string job = $"--job={Guid.NewGuid()}";
        string attempt = $"--failed-attempt={Guid.NewGuid()}";
        string[][] cases =
        [
            [command],
            [command, job],
            [command, "--job=invalid", attempt],
            [command, job, "--failed-attempt=invalid"],
            [command, job, "--failed-attempt=00000000000000000000000000000000"],
            [command, job, job, attempt],
            [command, job, attempt, attempt],
            [command, job, attempt, "--force"]
        ];
        foreach (string[] arguments in cases)
            Assert.Equal(2, await VideoFactoryHost.RunAsync(arguments));
    }

    [Theory]
    [InlineData("--job=not-a-guid")]
    [InlineData("--job=00000000000000000000000000000000")]
    public async Task DeliveryCompletionRejectsInvalidJob(string argument) =>
        Assert.Equal(2, await VideoFactoryHost.RunAsync(["delivery-complete", argument]));

    [Fact]
    public async Task DeliveryCompletionRequiresExistingStorageWithoutStartingTelegram()
    {
        string root = Path.Combine(Path.GetTempPath(), $"delivery-completion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            int code = await VideoFactoryHost.RunAsync(["delivery-complete", $"--job={Guid.NewGuid()}",
                $"--Paths:WorkspaceRoot={root}", "--Storage:DataRoot=data"]);
            Assert.Equal(1, code);
            Assert.False(Directory.Exists(Path.Combine(root, "data")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CleanupCommandPreviewsAndAppliesRetentionWithoutTelegram()
    {
        string root = Path.Combine(Path.GetTempPath(), $"cleanup-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        string cs = $"Data Source={Path.Combine(root, "data", "jobs.sqlite")};Pooling=False";
        string id = Guid.NewGuid().ToString("N");
        string jobDirectory = Path.Combine(root, "data", "jobs", id);
        Directory.CreateDirectory(jobDirectory);
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(jobDirectory, "media.bin"), [1, 2, 3]);
            await new SqliteMigrationRunner(cs).InitializeAsync(CancellationToken.None);
            await using (SqliteConnection connection = new(cs))
            {
                await connection.OpenAsync();
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO jobs (job_id, source_artifact_id, comment, requested_mode, captions_enabled,
                        music_enabled, status, stage, created_at, updated_at, completed_at)
                    VALUES ($id, 'source', 'private-comment', 0, 0, 0, 3, 8, '2000-01-01', '2000-01-01', '2000-01-01');
                    """;
                command.Parameters.AddWithValue("$id", id);
                await command.ExecuteNonQueryAsync();
            }
            string[] args = ["cleanup", $"--Paths:WorkspaceRoot={root}", "--Storage:DataRoot=data", "--Storage:DatabaseFileName=jobs.sqlite"];
            Assert.Equal(0, await VideoFactoryHost.RunAsync(args));
            Assert.True(Directory.Exists(jobDirectory));
            Assert.Equal(0, await VideoFactoryHost.RunAsync([.. args, "--apply"]));
            Assert.False(Directory.Exists(jobDirectory));
            Assert.Equal(0, await VideoFactoryHost.RunAsync([.. args, "--apply"]));
            SqliteConnection.ClearAllPools();
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UnknownCleanupSwitchReturnsUsageError()
    {
        Assert.Equal(2, await VideoFactoryHost.RunAsync(["cleanup", "--aply"]));
    }

    [Fact]
    public async Task CleanupWithoutDatabaseDoesNotCreateStorageOrRequireTelegram()
    {
        string root = Path.Combine(Path.GetTempPath(), $"cleanup-command-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            int code = await VideoFactoryHost.RunAsync(["cleanup", $"--Paths:WorkspaceRoot={root}", "--Storage:DataRoot=data"]);
            Assert.Equal(1, code);
            Assert.False(Directory.Exists(Path.Combine(root, "data")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AcceptanceEvidenceWithoutDatabaseWritesFailedReportWithoutCreatingStorage()
    {
        string root = Path.Combine(Path.GetTempPath(), $"acceptance-command-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string report = Path.Combine(root, "evidence.json");
        try
        {
            int code = await VideoFactoryHost.RunAsync([
                "acceptance-evidence",
                $"--job={Guid.NewGuid()}",
                $"--output={report}",
                $"--Paths:WorkspaceRoot={root}",
                "--Storage:DataRoot=data"
            ]);

            Assert.Equal(1, code);
            Assert.True(File.Exists(report));
            Assert.False(Directory.Exists(Path.Combine(root, "data")));
            string json = await File.ReadAllTextAsync(report);
            Assert.Contains("\"schemaVersion\": 2", json, StringComparison.Ordinal);
            Assert.Contains("\"successfulDeliveryCount\": 0", json, StringComparison.Ordinal);
            Assert.Contains("\"deliveryOutcome\": \"Failed\"", json, StringComparison.Ordinal);
            Assert.DoesNotContain("recipient", json, StringComparison.OrdinalIgnoreCase);
            Assert.True(await SatisfiesAcceptanceEvidenceV2SchemaAsync(json));
            JsonObject invalid = JsonNode.Parse(json)!.AsObject();
            invalid.Remove("uploadedSha256");
            Assert.False(await SatisfiesAcceptanceEvidenceV2SchemaAsync(invalid.ToJsonString()));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AcceptanceEvidenceWithInvalidJobReturnsUsageError()
    {
        Assert.Equal(2, await VideoFactoryHost.RunAsync([
            "acceptance-evidence", "--job=not-a-guid", "--output=evidence.json"
        ]));
    }

    [Fact]
    public async Task DeliveryReconciliationRequiresExplicitResolutionAndReason()
    {
        Assert.Equal(2, await VideoFactoryHost.RunAsync([
            "delivery-reconcile", $"--receipt={Guid.NewGuid()}", "--resolution=failed"
        ]));
    }

    [Fact]
    public async Task AcceptanceEvidenceForRunningJobReturnsInProgress()
    {
        string root = Path.Combine(Path.GetTempPath(), $"acceptance-running-{Guid.NewGuid():N}");
        string data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        string database = Path.Combine(data, "jobs.sqlite");
        string jobId = Guid.NewGuid().ToString("N");
        try
        {
            await new SqliteMigrationRunner($"Data Source={database};Pooling=False").InitializeAsync(CancellationToken.None);
            await using (SqliteConnection connection = new($"Data Source={database};Pooling=False"))
            {
                await connection.OpenAsync();
                await using SqliteCommand command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO jobs (job_id, source_artifact_id, comment, requested_mode, captions_enabled,
                        music_enabled, status, stage, created_at, updated_at, edit_tempo, requested_style)
                    VALUES ($job, 'source', '', 0, 0, 0, 1, 5, $now, $now, 1, 0);
                    """;
                command.Parameters.AddWithValue("$job", jobId);
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync();
            }
            string report = Path.Combine(root, "evidence.json");

            int code = await VideoFactoryHost.RunAsync([
                "acceptance-evidence", $"--job={jobId}", $"--output={report}",
                $"--Paths:WorkspaceRoot={root}", "--Storage:DataRoot=data"
            ]);

            string json = await File.ReadAllTextAsync(report);
            Assert.True(code == 3, json);
            Assert.Contains("\"outcome\": \"InProgress\"", json, StringComparison.Ordinal);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ValidConfigurationAcceptsCancellationBeforePolling()
    {
        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();

        int exitCode = await VideoFactoryHost.RunAsync(
            ["--Telegram:BotToken=test-token", "--Telegram:AllowedUserId=123456"],
            cancellation.Token);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task UnknownCommandReturnsUsageError()
    {
        int exitCode = await VideoFactoryHost.RunAsync(["unknown"]);

        Assert.Equal(2, exitCode);
    }

    private static async Task<bool> SatisfiesAcceptanceEvidenceV2SchemaAsync(string json)
    {
        string schemaPath = Path.Combine(FindRepositoryRoot(), "contracts", "acceptance-evidence.v2.schema.json");
        using JsonDocument schema = JsonDocument.Parse(await File.ReadAllTextAsync(schemaPath));
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("schemaVersion", out JsonElement version)
            || version.GetInt32() != schema.RootElement.GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetInt32())
            return false;
        HashSet<string> required = schema.RootElement.GetProperty("required").EnumerateArray()
            .Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal);
        HashSet<string> allowed = schema.RootElement.GetProperty("properties").EnumerateObject()
            .Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        HashSet<string> actual = root.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        return required.IsSubsetOf(actual) && actual.IsSubsetOf(allowed);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Ai_Video_Creator.slnx"))) return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Repository root was not found from the test output directory.");
    }
}
