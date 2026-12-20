using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

internal sealed class SdkMimicMcpSessionFactory : IMimicMcpSessionFactory
{
    private readonly MimicMcpAdapterOptions options;

    public SdkMimicMcpSessionFactory(MimicMcpAdapterOptions options)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public async Task<IMimicMcpSession> CreateAsync(
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "mimic-reference-style",
            Command = options.NodeExecutablePath,
            Arguments = [options.ServerEntryPath],
            WorkingDirectory = workingDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = CreateEnvironment(workingDirectory),
            ShutdownTimeout = options.ShutdownTimeout
        });
        McpClient client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions
            {
                ClientInfo = new Implementation
                {
                    Name = "ai-video-factory-mimic-adapter",
                    Version = "1.0.0"
                },
                ProtocolVersion = "2025-03-26",
                InitializationTimeout = options.Deadline
            },
            cancellationToken: cancellationToken);
        return new SdkMimicMcpSession(client);
    }

    private static Dictionary<string, string?> CreateEnvironment(string workingDirectory)
    {
        string[] allowedNames =
        [
            "COMSPEC", "LOCALAPPDATA", "PATH", "PATHEXT", "SYSTEMROOT",
            "TEMP", "TMP", "USERPROFILE", "WINDIR"
        ];
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in allowedNames)
        {
            string? value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(value)) environment[name] = value;
        }
        // Временные файлы Node и дочерних инструментов должны попадать под runtime budget.
        environment["TEMP"] = workingDirectory;
        environment["TMP"] = workingDirectory;
        environment["TMPDIR"] = workingDirectory;
        return environment;
    }

    private sealed class SdkMimicMcpSession(McpClient client) : IMimicMcpSession
    {
        public string? ServerVersion => client.ServerInfo?.Version;

        public async Task<IReadOnlyList<MimicMcpTool>> ListToolsAsync(CancellationToken cancellationToken)
        {
            IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            return tools.Select(static tool =>
                    new MimicMcpTool(
                        tool.Name,
                        MimicSchemaHash.Compute(tool.JsonSchema.GetRawText()) ?? string.Empty))
                .ToArray();
        }

        public async Task<MimicMcpCallResult> CallToolAsync(
            string toolName,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken)
        {
            CallToolResult result = await client.CallToolAsync(
                toolName,
                arguments,
                cancellationToken: cancellationToken);
            return new MimicMcpCallResult(
                result.IsError == true,
                result.Content.OfType<TextContentBlock>().Select(static block => block.Text).ToArray());
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
