using System.Text.Json;

internal static class CodexServerFake
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (Environment.GetEnvironmentVariable("ACCESS_TOKEN") != "synthetic-access-token"
            || Environment.GetEnvironmentVariable("OPENAI_API_KEY") is not null
            || Environment.GetEnvironmentVariable("VF_CODEX_PARENT_SENTINEL") is not null
            || args.Any(argument => argument.Contains("synthetic-access-token", StringComparison.Ordinal))
            || Environment.GetEnvironmentVariable("CODEX_HOME") is not { } home
            || !home.StartsWith(Environment.CurrentDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || Environment.GetEnvironmentVariable("TMPDIR") is not { } temporary
            || home.StartsWith(temporary + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || !Directory.Exists(temporary)
            || !args.Contains("default_permissions=\"video_analysis\"")
            || !args.Contains("permissions.video_analysis.filesystem={ \":root\" = \"deny\", \":workspace_roots\" = \"read\" }")
            || !args.Contains("permissions.video_analysis.network.enabled=false")
            || args.Any(argument => argument.StartsWith("sandbox_mode=", StringComparison.Ordinal))
            || !args.Contains("features.shell_tool=false") || !args.Contains("web_search=\"disabled\"")) return 3;
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var message = document.RootElement;
            string? method = message.GetProperty("method").GetString();
            if (method == "initialized") continue;
            int id = message.GetProperty("id").GetInt32();
            if (method == "initialize")
                await WriteAsync(new { id, result = new { userAgent = "codex/0.180.0" } });
            else if (method == "thread/start")
                await WriteAsync(new { id, result = new { thread = new { id = "thread-1" } } });
            else if (method == "turn/start")
            {
                var parameters = message.GetProperty("params");
                if (parameters.GetProperty("model").GetString() == "test-proxy-environment"
                    && (Environment.GetEnvironmentVariable("HTTPS_PROXY") != "http://test-user:test-password@127.0.0.1:12345"
                        || Environment.GetEnvironmentVariable("HTTP_PROXY") != "http://127.0.0.1:12346"
                        || Environment.GetEnvironmentVariable("NO_PROXY") != "localhost,127.0.0.1")) return 6;
                if (parameters.GetProperty("model").GetString() is "test-stdout-flood" or "test-stderr-flood" or "test-deadline")
                {
                    string? model = parameters.GetProperty("model").GetString();
                    if (model == "test-stdout-flood") await Console.Out.WriteAsync(new string('x', 2_097_152));
                    if (model == "test-stderr-flood") await Console.Error.WriteAsync(new string('x', 2_097_152));
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                }
                if (parameters.GetProperty("model").GetString() == "test-hang")
                {
                    using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
                    { UseShellExecute = false, ArgumentList = { "child-loop" } })!;
                    await using (var marker = new FileStream("child.pid.tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        await marker.WriteAsync(System.Text.Encoding.UTF8.GetBytes(child.Id.ToString()));
                        await marker.FlushAsync();
                        // Воспроизводим задержку публикации маркера под нагрузкой.
                        await Task.Delay(250);
                    }
                    File.Move("child.pid.tmp", "child.pid");
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                }
                if (parameters.GetProperty("outputSchema").GetProperty("type").GetString() != "object") return 4;
                foreach (var image in parameters.GetProperty("input").EnumerateArray().Skip(1))
                {
                    string path = image.GetProperty("path").GetString()!;
                    if (!Path.GetFullPath(path).StartsWith(Environment.CurrentDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                        || !File.Exists(path)) return 5;
                }
                await WriteAsync(new { id, result = new { turn = new { id = "turn-1", status = "inProgress" } } });
                await WriteAsync(new { method = "item/completed", @params = new { threadId = "thread-1", turnId = "turn-1", item = new { id = "answer", type = "agentMessage", phase = "final_answer", text = "{\"ok\":true}" } } });
                await WriteAsync(new { method = "turn/completed", @params = new { threadId = "thread-1", turn = new { id = "turn-1", status = "completed" } } });
            }
        }
        return 0;
    }

    private static async Task WriteAsync(object message)
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(message));
        await Console.Out.FlushAsync();
    }
}
