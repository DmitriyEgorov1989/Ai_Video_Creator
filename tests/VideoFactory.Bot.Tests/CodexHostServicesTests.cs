using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VideoFactory.Bot.Authentication;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.Bot.Tests;

public sealed class CodexHostServicesTests
{
    [Fact]
    public async Task HostCompositionSharesOneInMemorySessionWithCodexFactoryAndCommands()
    {
        string root = Directory.CreateTempSubdirectory("codex-composition-").FullName;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Codex:Enabled"] = "true", ["Codex:SessionDirectory"] = root,
                ["Codex:ExecutablePath"] = Path.Combine(root, "missing-codex"), ["Codex:ExecutableSha256"] = new string('0', 64)
            }).Build();
            var services = new ServiceCollection();
            services.AddCodexAuthentication(configuration, root);
            await using var provider = services.BuildServiceProvider();
            var auth = provider.GetRequiredService<IChatGptAuthorization>();
            Assert.Same(auth, provider.GetRequiredService<IChatGptAccessTokenSource>());
            var worker = provider.GetServices<IHostedService>().Single();
            await worker.StartAsync(stop.Token);
            try
            {
                Assert.Equal(0, await VideoFactoryHost.RunAsync(["codex-status", "--Codex:SessionDirectory=" + root], stop.Token));
                var factory = provider.GetRequiredService<ICodexSessionFactory>();
                Assert.Null(await factory.OpenAsync(new AiRequest("test", "Return JSON", "test", "{}", [], 128, 0), stop.Token));
                Assert.Equal("codex", provider.GetRequiredKeyedService<IAiProvider>("codex").Id);
            }
            finally { await worker.StopAsync(CancellationToken.None); }
        }
        finally { Directory.Delete(root, true); }
    }
}
