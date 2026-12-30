using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using VideoFactory.VideoProduction.Application.Ai;

namespace VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

/// <summary>Запускает закреплённый app-server с отдельными каталогами и окружением.</summary>
public sealed class CodexProcessSessionFactory : ICodexSessionFactory
{
    private readonly string executablePath;
    private readonly string executableSha256;
    private readonly string temporaryRoot;
    private readonly Func<CancellationToken, Task<string?>> accessToken;
    private readonly Dictionary<string, string> proxyEnvironment = new(StringComparer.Ordinal);
    private static readonly string[] ProxyVariableNames =
        ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY", "http_proxy", "https_proxy", "all_proxy", "no_proxy"];

    /// <summary>Создаёт фабрику; функция возвращает OAuth-токен приложения в памяти либо null при отсутствии входа.</summary>
    /// <param name="executablePath">Абсолютный путь CLI; null недопустим.</param>
    /// <param name="executableSha256">Ожидаемый SHA-256 CLI; null недопустим.</param>
    /// <param name="temporaryRoot">Абсолютный путь временного каталога; null недопустим.</param>
    /// <param name="accessToken">Источник токена; сама функция не допускает null.</param>
    /// <param name="proxyEnvironment">Настройки прокси из доверенной конфигурации. null означает текущие переменные процесса; пустой словарь отключает наследование. Посторонние ключи игнорируются, значения не журналируются.</param>
    public CodexProcessSessionFactory(string executablePath, string executableSha256, string temporaryRoot,
        Func<CancellationToken, Task<string?>> accessToken, IReadOnlyDictionary<string, string>? proxyEnvironment = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryRoot);
        ArgumentNullException.ThrowIfNull(accessToken);
        if (!Path.IsPathFullyQualified(executablePath) || !Path.IsPathFullyQualified(temporaryRoot))
            throw new ArgumentException("Codex paths must be absolute.");
        this.executablePath = executablePath;
        this.executableSha256 = executableSha256;
        this.temporaryRoot = temporaryRoot;
        this.accessToken = accessToken;
        foreach (string name in ProxyVariableNames)
        {
            string? value = proxyEnvironment is null ? Environment.GetEnvironmentVariable(name)
                : proxyEnvironment.TryGetValue(name, out var configured) ? configured : null;
            if (!string.IsNullOrWhiteSpace(value)) this.proxyEnvironment[name] = value;
        }
    }

    /// <inheritdoc />
    public async Task<ICodexSession?> OpenAsync(AiRequest request, CancellationToken cancellationToken)
    {
        var token = await accessToken(cancellationToken);
        if (string.IsNullOrWhiteSpace(token)) return null;
        await using (var binary = File.OpenRead(executablePath))
            if (!string.Equals(Convert.ToHexStringLower(await SHA256.HashDataAsync(binary, cancellationToken)), executableSha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("codex.executable_hash_mismatch");
        if (!Directory.Exists(temporaryRoot)) throw new IOException("codex.temporary_root_missing");
        string directory = Path.Combine(temporaryRoot, "vf-codex-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        Process? process = null;
        try
        {
            string home = Path.Combine(directory, "home");
            Directory.CreateDirectory(home);
            // CLI не создаёт вспомогательные исполняемые файлы, если CODEX_HOME находится внутри TMPDIR.
            string temporary = Path.Combine(directory, "tmp");
            Directory.CreateDirectory(temporary);
            var images = new List<string>();
            for (int index = 0; index < request.Images.Length; index++)
            {
                string path = Path.Combine(directory, $"frame-{index}.jpg");
                await File.WriteAllBytesAsync(path, request.Images[index].JpegBytes.ToArray(), cancellationToken);
                images.Add(path);
            }
            var start = new ProcessStartInfo(executablePath)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.Environment.Clear();
            foreach (string key in new[] { "SystemRoot", "WINDIR", "DOTNET_ROOT", "DOTNET_ROOT_X64" })
                if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
            foreach (var setting in proxyEnvironment) start.Environment[setting.Key] = setting.Value;
            start.Environment["HOME"] = home;
            start.Environment["USERPROFILE"] = home;
            start.Environment["CODEX_HOME"] = home;
            start.Environment["TMP"] = temporary;
            start.Environment["TEMP"] = temporary;
            start.Environment["TMPDIR"] = temporary;
            start.Environment["ACCESS_TOKEN"] = token;
            start.ArgumentList.Add("app-server");
            start.ArgumentList.Add("--listen");
            start.ArgumentList.Add("stdio://");
            foreach (string setting in Settings)
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(setting);
            }
            process = new Process { StartInfo = start };
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start()) throw new IOException("codex.start_failed");
            // Убираем копии токена и настроек прокси из объекта запуска после передачи окружения ОС.
            start.Environment.Clear();
            return new ProcessSession(process, directory, images, cancellationToken);
        }
        catch
        {
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                process.Dispose();
            }
            Directory.Delete(directory, recursive: true);
            throw;
        }
    }

    private static readonly string[] Settings =
    [
        "model_provider=\"openai_chatgpt_plan\"",
        "model_providers.openai_chatgpt_plan.name=\"ChatGPT plan\"",
        "model_providers.openai_chatgpt_plan.base_url=\"https://api.openai.com/v1\"",
        "model_providers.openai_chatgpt_plan.env_key=\"ACCESS_TOKEN\"",
        "model_providers.openai_chatgpt_plan.wire_api=\"responses\"",
        "model_providers.openai_chatgpt_plan.requires_openai_auth=false",
        "model_providers.openai_chatgpt_plan.supports_websockets=false",
        "model_providers.openai_chatgpt_plan.request_max_retries=0",
        "model_providers.openai_chatgpt_plan.stream_max_retries=0",
        // Legacy sandbox_mode и RPC sandboxPolicy переопределяют профиль и не должны смешиваться с ним.
        "approval_policy=\"never\"", "default_permissions=\"video_analysis\"",
        "permissions.video_analysis.filesystem={ \":root\" = \"deny\", \":workspace_roots\" = \"read\" }",
        "permissions.video_analysis.network.enabled=false", "features.shell_tool=false",
        "web_search=\"disabled\"", "features.apps=false", "apps._default.enabled=false",
        "features.hooks=false", "features.memories=false", "features.view_image=false", "agents.enabled=false",
        "skills.bundled.enabled=false", "skills.include_instructions=false", "plugins._default.enabled=false",
        "mcp_servers={}", "project_doc_max_bytes=0", "history.persistence=\"none\"",
        "check_for_update_on_startup=false", "analytics.enabled=false", "feedback.enabled=false"
    ];

    private sealed class ProcessSession : ICodexSession
    {
        private readonly Process process;
        private readonly CancellationTokenRegistration cancellation;
        private readonly Task stderr;
        private readonly char[] character = new char[1];
        private long charactersRead;
        private int stderrLimitExceeded;
        public string WorkingDirectory { get; }
        public IReadOnlyList<string> ImagePaths { get; }

        public ProcessSession(Process process, string directory, IReadOnlyList<string> images, CancellationToken token)
        {
            this.process = process;
            WorkingDirectory = directory;
            ImagePaths = images;
            cancellation = token.Register(Stop);
            stderr = DrainErrorAsync();
        }

        public async Task SendAsync(string json, CancellationToken cancellationToken)
        {
            await process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
        }

        public async Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            var line = new StringBuilder();
            while (await process.StandardOutput.ReadAsync(character.AsMemory(), cancellationToken) != 0)
            {
                if (++charactersRead > 8_388_608 || line.Length >= 1_048_576 || Volatile.Read(ref stderrLimitExceeded) != 0)
                    throw new IOException("codex.output_limit");
                if (character[0] == '\n') return line.ToString();
                line.Append(character[0]);
            }
            // Оборванная строка не является законченным JSONL-сообщением.
            return null;
        }

        private async Task DrainErrorAsync()
        {
            char[] buffer = new char[4096];
            long total = 0;
            int count;
            while ((count = await process.StandardError.ReadAsync(buffer)) > 0)
                if ((total += count) > 1_048_576)
                {
                    Interlocked.Exchange(ref stderrLimitExceeded, 1);
                    Stop();
                    break;
                }
        }

        private void Stop()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }

        public async ValueTask DisposeAsync()
        {
            await cancellation.DisposeAsync();
            Stop();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await stderr.WaitAsync(timeout.Token);
            }
            finally
            {
                process.Dispose();
                Directory.Delete(WorkingDirectory, recursive: true);
            }
        }
    }
}
