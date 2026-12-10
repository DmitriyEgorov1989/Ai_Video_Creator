namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

internal sealed record MimicMcpTool(string Name, string InputSchemaSha256);

internal sealed record MimicMcpCallResult(bool IsError, IReadOnlyList<string> TextContent);

internal interface IMimicMcpSession : IAsyncDisposable
{
    string? ServerVersion { get; }

    Task<IReadOnlyList<MimicMcpTool>> ListToolsAsync(CancellationToken cancellationToken);

    Task<MimicMcpCallResult> CallToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken);
}

internal interface IMimicMcpSessionFactory
{
    Task<IMimicMcpSession> CreateAsync(string workingDirectory, CancellationToken cancellationToken);
}
