using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using VideoFactory.Bot.Configuration;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.Bot.Authentication;

/// <summary>Стартовые команды управления OAuth работающего Host без запуска Telegram или передачи credentials аргументами.</summary>
public static class CodexAuthCommands
{
    /// <summary>Выполняет команду; args не допускает null. Код 2 означает неверные аргументы, 1 — недоступность или отказ.</summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        if (args[0] is not ("codex-login" or "codex-status" or "codex-logout" or "codex-auth-relay" or "codex-auth-host")
            || args.Skip(1).Any(a => !a.StartsWith("--container=", StringComparison.Ordinal)
                && !(a.StartsWith("--", StringComparison.Ordinal) && a.Contains(':') && a.Contains('=')))) return 2;
        string[] containers = args.Skip(1).Where(a => a.StartsWith("--container=", StringComparison.Ordinal)).ToArray();
        if (containers.Length > 1 || containers.Length == 1 && (args[0] is "codex-auth-relay" or "codex-auth-host"
            || !Regex.IsMatch(containers[0][12..], "^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}$", RegexOptions.CultureInvariant))) return 2;
        string? container = containers.Length == 1 ? containers[0][12..] : null;
        var builder = Host.CreateApplicationBuilder(args.Skip(1).Where(a => !a.StartsWith("--container=", StringComparison.Ordinal)).ToArray());
        string? dotEnv = DotEnvLoader.Find(builder.Environment.ContentRootPath);
        if (dotEnv is not null) DotEnvLoader.Add(builder.Configuration, dotEnv);
        string workspace = Path.GetFullPath(builder.Configuration["Paths:WorkspaceRoot"] ?? builder.Environment.ContentRootPath,
            builder.Environment.ContentRootPath);
        string directory = ResolveDirectory(builder.Configuration, workspace);
        try
        {
            if (args[0] == "codex-auth-host")
            {
                builder.Configuration["Codex:Enabled"] = "true";
                builder.Logging.ClearProviders();
                builder.Services.AddCodexAuthentication(builder.Configuration, workspace);
                using var host = builder.Build();
                Console.WriteLine("Host авторизации запущен. Для входа выполните codex-login в другом терминале; остановка — Ctrl+C.");
                await host.RunAsync(cancellationToken);
                return 0;
            }
            if (args[0] == "codex-auth-relay")
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                var request = await CodexAuthChannel.ReadAsync<CodexAuthRequest>(Console.OpenStandardInput(), deadline.Token);
                var response = await CodexAuthChannel.SendAsync(directory, request, deadline.Token);
                await CodexAuthChannel.WriteAsync(Console.OpenStandardOutput(), response, deadline.Token);
                return 0;
            }
            async Task<CodexAuthResponse> Send(CodexAuthRequest request, CancellationToken token)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                return container is null ? await CodexAuthChannel.SendAsync(directory, request, deadline.Token)
                    : await SendDockerAsync(container, request, deadline.Token);
            }
            CodexAuthResponse result;
            if (args[0] == "codex-login")
            {
                using var browser = new ChatGptBrowserLogin();
                Console.WriteLine("Открывается браузер для входа в ChatGPT. Ожидание ограничено 5 минутами.");
                result = await browser.RunAsync(Send, uri =>
                {
                    using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                }, cancellationToken);
            }
            else result = await Send(new(args[0] == "codex-status" ? "status" : "logout"), cancellationToken);
            if (result.Status is { } status)
            {
                Console.WriteLine(status.State switch
                {
                    ChatGptSessionState.Connected => "ChatGPT подключён.",
                    ChatGptSessionState.TemporarilyUnavailable => "Обновление сессии временно недоступно.",
                    _ => "Требуется вход в ChatGPT."
                });
                if (status.ErrorCode == "oauth.local_logout_only")
                    Console.WriteLine("Локальная сессия очищена. Серверный отзыв не подтверждён; отключить приложение можно в настройках ChatGPT.");
                else if (status.ErrorCode is not null) Console.WriteLine(status.ErrorCode);
            }
            string? error = result.ErrorCode ?? result.Login?.ErrorCode;
            if (error is not null) Console.Error.WriteLine(error);
            return error is null && (args[0] != "codex-login" || result.Status is { State: ChatGptSessionState.Connected, ErrorCode: null }) ? 0 : 1;
        }
        catch (Exception exception) when (exception is IOException or SocketException or JsonException or OperationCanceledException
            or System.ComponentModel.Win32Exception or System.Net.HttpListenerException)
        {
            Console.Error.WriteLine("Команда авторизации не завершена. Проверьте запуск Host и доступ к локальному каналу.");
            return 1;
        }
    }

    /// <summary>Определяет каталог метаданных и канала относительно workspace; конфигурация и workspace не допускают null.</summary>
    public static string ResolveDirectory(IConfiguration configuration, string workspace) => Path.GetFullPath(
        configuration["Codex:SessionDirectory"] ?? Path.Combine(configuration["Storage:DataRoot"] ?? "data", "codex-auth"), workspace);

    private static async Task<CodexAuthResponse> SendDockerAsync(string container, CodexAuthRequest request, CancellationToken token)
    {
        var start = new ProcessStartInfo("docker")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "exec", "-i", container, "dotnet", "/opt/video-factory/VideoFactory.Bot.dll", "codex-auth-relay" })
            start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        process.Start();
        try
        {
            Task errorDrain = DrainAsync(process.StandardError, token);
            await CodexAuthChannel.WriteAsync(process.StandardInput.BaseStream, request, token);
            process.StandardInput.Close();
            var response = await CodexAuthChannel.ReadAsync<CodexAuthResponse>(process.StandardOutput.BaseStream, token);
            await process.WaitForExitAsync(token);
            await errorDrain;
            return process.ExitCode == 0 ? response : new(ErrorCode: "oauth.docker_relay_failed");
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); } }
    }

    private static async Task DrainAsync(StreamReader reader, CancellationToken token)
    {
        char[] buffer = new char[1024];
        int total = 0, count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
            if ((total += count) > 16_384) throw new IOException("oauth.docker_output_limit");
    }
}
