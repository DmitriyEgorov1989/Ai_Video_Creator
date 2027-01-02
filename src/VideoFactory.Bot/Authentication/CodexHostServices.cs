using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.Bot.Authentication;

/// <summary>Регистрация единственного владельца OAuth-сессии и её потребителей в основном Host.</summary>
public static class CodexHostServices
{
    /// <summary>Подключает авторизацию при Codex:Enabled=true; аргументы не допускают null.</summary>
    public static IServiceCollection AddCodexAuthentication(this IServiceCollection services, IConfiguration configuration, string workspace)
    {
        if (!configuration.GetValue<bool>("Codex:Enabled")) return services;
        string directory = CodexAuthCommands.ResolveDirectory(configuration, workspace);
        services.AddKeyedSingleton<HttpClient>("codex-oauth", (_, _) => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 65_536 });
        services.AddSingleton(services => new ChatGptAuthorization(services.GetRequiredKeyedService<HttpClient>("codex-oauth"), directory,
            operations: services.GetService<IAiOperationStore>()));
        services.AddSingleton<IChatGptAuthorization>(services => services.GetRequiredService<ChatGptAuthorization>());
        services.AddSingleton<IChatGptAccessTokenSource>(services => services.GetRequiredService<ChatGptAuthorization>());
        services.AddSingleton<IChatGptAuthenticationRecovery>(services => services.GetRequiredService<ChatGptAuthorization>());
        services.AddSingleton<ICodexSessionFactory>(services => new CodexProcessSessionFactory(
            Path.GetFullPath(configuration["Codex:ExecutablePath"] ?? "tools/codex/codex", workspace),
            configuration["Codex:ExecutableSha256"] ?? throw new InvalidOperationException("Codex:ExecutableSha256 is required before inference."),
            Path.GetTempPath(), services.GetRequiredService<IChatGptAccessTokenSource>().GetAccessTokenAsync));
        services.AddKeyedSingleton<IAiProvider>("codex", (services, _) => new CodexAppServerProvider(services.GetRequiredService<ICodexSessionFactory>(),
            authorization: services.GetRequiredService<IChatGptAuthorization>()));
        services.AddSingleton(services => new AiCallExecutor([services.GetRequiredKeyedService<IAiProvider>("codex")],
            services.GetRequiredService<IAiOperationStore>(), authenticationRecovery: services.GetRequiredService<IChatGptAuthenticationRecovery>()));
        services.AddHostedService(services => new CodexAuthorizationWorker(directory, services.GetRequiredService<IChatGptAuthorization>()));
        return services;
    }

    private sealed class CodexAuthorizationWorker(string directory, IChatGptAuthorization authorization) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => CodexAuthChannel.RunServerAsync(directory, authorization, stoppingToken);
    }
}
