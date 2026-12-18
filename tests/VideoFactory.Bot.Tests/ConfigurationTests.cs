using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using VideoFactory.Bot.Configuration;

namespace VideoFactory.Bot.Tests;

public sealed class ConfigurationTests
{
    [Theory]
    [InlineData("MinimumFreeBytes")]
    [InlineData("JobQuotaBytes")]
    [InlineData("CompletedJobRetentionDays")]
    public void InvalidStoragePolicyIsRejected(string key)
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [$"Storage:{key}"] = "-1"
        });
        using ServiceProvider services = BuildServices(configuration);
        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<StorageOptions>>().Value);
        Assert.Contains(exception.Failures, message => message.Contains($"Storage:{key}", StringComparison.Ordinal));
    }

    [Fact]
    public void ConfigurationBindsTypedOptions()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Telegram:BotToken"] = "test-token",
            ["Telegram:AllowedUserId"] = "123456",
            ["Telegram:ProgressMessageIntervalSeconds"] = "7",
            ["Paths:WorkspaceRoot"] = "workspace",
            ["Storage:DataRoot"] = "data",
            ["Storage:DatabaseFileName"] = "jobs.sqlite",
            ["Limits:MaxInputDurationSeconds"] = "900"
        });

        ServiceProvider services = BuildServices(configuration);

        TelegramOptions telegram = services.GetRequiredService<IOptions<TelegramOptions>>().Value;
        PathsOptions paths = services.GetRequiredService<IOptions<PathsOptions>>().Value;
        StorageOptions storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        LimitsOptions limits = services.GetRequiredService<IOptions<LimitsOptions>>().Value;

        Assert.Equal("test-token", telegram.BotToken);
        Assert.Equal(123456, telegram.AllowedUserId);
        Assert.Equal(7, telegram.ProgressMessageIntervalSeconds);
        Assert.Equal("workspace", paths.WorkspaceRoot);
        Assert.Equal("data", storage.DataRoot);
        Assert.Equal("jobs.sqlite", storage.DatabaseFileName);
        Assert.Equal(900, limits.MaxInputDurationSeconds);
    }

    [Fact]
    public void MissingTelegramTokenIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Telegram:AllowedUserId"] = "123456"
        });

        ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<TelegramOptions>>().Value);

        Assert.Contains("Telegram:BotToken is required.", exception.Failures);
    }

    [Fact]
    public void PlanningBudgetAboveApprovedCapIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Planning:JobLimitUsd"] = "0.11"
        });
        using ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<PlanningOptions>>().Value);

        Assert.Contains("Planning:JobLimitUsd must not exceed 0.10 USD.", exception.Failures);
    }

    [Fact]
    public void StyleProfileVisionConfidenceThresholdOutsideUnitIntervalIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["StyleProfileVision:ConfidenceThresholdFraction"] = "1.01"
        });
        using ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<StyleProfileVisionOptions>>().Value);

        Assert.Contains(
            "StyleProfileVision:ConfidenceThresholdFraction must be between 0 and 1.",
            exception.Failures);
    }

    [Fact]
    public void EmptyStyleProfileVisionModelIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["StyleProfileVision:Model"] = " "
        });
        using ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<StyleProfileVisionOptions>>().Value);

        Assert.Contains("StyleProfileVision:Model is required.", exception.Failures);
    }

    [Fact]
    public void UnsupportedStyleProfileVisionModelIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["StyleProfileVision:Model"] = "text-only-model"
        });
        using ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<StyleProfileVisionOptions>>().Value);

        Assert.Contains("StyleProfileVision:Model must be 'deepseek-flash'.", exception.Failures);
    }

    [Fact]
    public void MimicDeadlineMustExceedShutdownTimeout()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Mimic:DeadlineSeconds"] = "5",
            ["Mimic:ShutdownTimeoutSeconds"] = "5"
        });
        using ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<MimicOptions>>().Value);

        Assert.Contains("Mimic deadline must exceed shutdown timeout.", exception.Failures);
    }

    [Theory]
    [InlineData("C:\\outside")]
    [InlineData("\\outside")]
    [InlineData("../outside")]
    public void MimicWorkspaceMustStayInsideApplicationWorkspace(string workspacePath)
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Mimic:WorkspacePath"] = workspacePath
        });
        using ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<MimicOptions>>().Value);

        Assert.Contains("Mimic:WorkspacePath must be a contained relative path.", exception.Failures);
    }

    [Fact]
    public void NonPositiveTelegramProgressIntervalIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Telegram:ProgressMessageIntervalSeconds"] = "0"
        });

        ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<TelegramOptions>>().Value);

        Assert.Contains(
            "Telegram:ProgressMessageIntervalSeconds must be greater than zero.",
            exception.Failures);
    }

    [Fact]
    public void DatabaseFileNameCannotContainDirectory()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Storage:DatabaseFileName"] = "nested/jobs.sqlite"
        });

        ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<StorageOptions>>().Value);

        Assert.Contains("Storage:DatabaseFileName must be a file name without a directory.", exception.Failures);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveInputDurationLimitIsRejected(int maxInputDurationSeconds)
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["Limits:MaxInputDurationSeconds"] = maxInputDurationSeconds.ToString()
        });

        ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<LimitsOptions>>().Value);

        Assert.Contains("Limits:MaxInputDurationSeconds must be greater than zero.", exception.Failures);
    }

    [Fact]
    public void ProcessTimeoutsBindSecondsAndOutputLimit()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["ProcessTimeouts:ProbeSeconds"] = "11",
            ["ProcessTimeouts:DecodeSeconds"] = "22",
            ["ProcessTimeouts:NormalizeSeconds"] = "33",
            ["ProcessTimeouts:RenderSeconds"] = "44",
            ["ProcessTimeouts:MaxOutputBytes"] = "555"
        });

        ServiceProvider services = BuildServices(configuration);

        ProcessTimeoutOptions options = services
            .GetRequiredService<IOptions<ProcessTimeoutOptions>>()
            .Value;

        Assert.Equal(11, options.ProbeSeconds);
        Assert.Equal(22, options.DecodeSeconds);
        Assert.Equal(33, options.NormalizeSeconds);
        Assert.Equal(44, options.RenderSeconds);
        Assert.Equal(555, options.MaxOutputBytes);
    }

    [Theory]
    [InlineData("ProbeSeconds")]
    [InlineData("DecodeSeconds")]
    [InlineData("NormalizeSeconds")]
    [InlineData("RenderSeconds")]
    [InlineData("MaxOutputBytes")]
    public void NonPositiveProcessTimeoutValueIsRejected(string propertyName)
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [$"ProcessTimeouts:{propertyName}"] = "0"
        });

        ServiceProvider services = BuildServices(configuration);

        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value);

        Assert.Contains(
            exception.Failures,
            failure => failure.Contains($"ProcessTimeouts:{propertyName}", StringComparison.Ordinal));
    }

    [Fact]
    public void UnsupportedAiProviderIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["AiApi:Provider"] = "other",
            ["AiApi:ApiKey"] = "test-key",
            ["AiApi:Model"] = "model"
        });

        using ServiceProvider services = BuildServices(configuration);
        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<AiApiOptions>>().Value);

        Assert.Contains("AiApi:Provider must be 'deepseek'.", exception.Failures);
    }

    [Fact]
    public void NegativeAiTokenPriceIsRejected()
    {
        IConfiguration configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["AiApi:InputCacheMissPriceUsdPerMillionTokens"] = "-0.1"
        });

        using ServiceProvider services = BuildServices(configuration);
        OptionsValidationException exception = Assert.Throws<OptionsValidationException>(
            () => services.GetRequiredService<IOptions<AiApiOptions>>().Value);

        Assert.Contains("AiApi token prices must not be negative.", exception.Failures);
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    private static ServiceProvider BuildServices(IConfiguration configuration)
    {
        ServiceCollection services = new();
        services.AddVideoFactoryConfiguration(configuration, validateOnStart: false);
        return services.BuildServiceProvider();
    }
}
