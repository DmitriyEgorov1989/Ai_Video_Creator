using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.VideoProduction.IntegrationTests.Ai;

public sealed class CodexAuthChannelTests
{
    [Fact]
    public async Task PrivateChannelControlsLiveSessionWithoutTransportingTokens()
    {
        string root = Directory.CreateTempSubdirectory("codex-channel-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var http = new HttpClient();
        using var authorization = new ChatGptAuthorization(http, root);
        Task? server = null;
        try
        {
            server = CodexAuthChannel.RunServerAsync(root, authorization, stop.Token);
            var status = await CodexAuthChannel.SendAsync(root, new("status"), stop.Token);
            Assert.Equal(ChatGptSessionState.LoginRequired, status.Status!.State);
            var start = await CodexAuthChannel.SendAsync(root, new("begin", "http://127.0.0.1:54321/auth/callback"), stop.Token);
            Assert.NotNull(start.Login?.AuthorizationUri);
            var invalid = await CodexAuthChannel.SendAsync(root, new("export-token"), stop.Token);
            Assert.Equal("oauth.command_invalid", invalid.ErrorCode);
            var logout = await CodexAuthChannel.SendAsync(root, new("logout"), stop.Token);
            Assert.Equal("oauth.local_logout_only", logout.Status!.ErrorCode);
        }
        finally
        {
            await stop.CancelAsync();
            if (server is not null) await server;
            Directory.Delete(root, true);
        }
    }
}
