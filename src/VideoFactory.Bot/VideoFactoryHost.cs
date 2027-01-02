using Microsoft.Extensions.Options;
using VideoFactory.Bot.Configuration;
using VideoFactory.Bot.Diagnostics;
using VideoFactory.Bot.Logging;
using VideoFactory.Bot.Telegram;
using VideoFactory.Bot.Workers;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Application.Jobs.Queue;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Pipeline;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Rendering;
using VideoFactory.VideoProduction.Application.Stages;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Queue;
using VideoFactory.VideoProduction.Infrastructure.Processes;
using VideoFactory.VideoProduction.Infrastructure.Media;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.Infrastructure.Analysis;
using VideoFactory.VideoProduction.Infrastructure.Rendering;
using VideoFactory.VideoProduction.Infrastructure.Pipeline;
using VideoFactory.VideoProduction.Infrastructure.QualityAssurance;
using VideoFactory.VideoProduction.Infrastructure.Packaging;
using VideoFactory.VideoProduction.Infrastructure.Delivery;
using VideoFactory.VideoProduction.Infrastructure.Planning;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;
using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Application.Jobs.Cancellation;
using VideoFactory.VideoProduction.Application.Events;
using VideoFactory.VideoProduction.Application.Critique;
using VideoFactory.VideoProduction.Application.Variants;
using VideoFactory.VideoProduction.Application.TelegramIntake;
using VideoFactory.VideoProduction.Application.Acceptance;
using VideoFactory.VideoProduction.Infrastructure.Acceptance;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using System.Text.Json;
using Telegram.Bot;

namespace VideoFactory.Bot;

public static class VideoFactoryHost
{
    public static async Task<int> RunAsync(
        string[] args,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (args.Length > 0 && args[0].StartsWith("codex-", StringComparison.Ordinal))
            return await Authentication.CodexAuthCommands.RunAsync(args, cancellationToken);

        bool diagnosticMode = args is ["diagnose"];
        bool cleanupMode = args.Length > 0 && args[0] == "cleanup";
        bool acceptanceMode = args.Length > 0 && args[0] == "acceptance-evidence";
        bool reconciliationMode = args.Length > 0 && args[0] == "delivery-reconcile";
        bool completionMode = args.Length > 0 && args[0] == "delivery-complete";
        bool profileApprovalMode = args.Length > 0 && args[0] == "style-profile-approve";
        bool profileRefreshMode = args.Length > 0 && args[0] == "style-profile-refresh" || profileApprovalMode;
        string[] appearanceFiles = profileApprovalMode ? args.Skip(1).Where(a => a.StartsWith("--appearance=", StringComparison.Ordinal)).ToArray() : [];
        string[] previewFiles = profileApprovalMode ? args.Skip(1).Where(a => a.StartsWith("--preview=", StringComparison.Ordinal)).ToArray() : [];
        if (profileApprovalMode && (appearanceFiles.Length != 1 || previewFiles.Length != 1
            || string.IsNullOrWhiteSpace(appearanceFiles[0][13..]) || string.IsNullOrWhiteSpace(previewFiles[0][10..])))
        {
            Console.Error.WriteLine("Use 'style-profile-approve --revision=<guid> --session=<guid> --appearance=<json> --preview=<mp4>'.");
            return 2;
        }
        string[] refreshRevisions = profileRefreshMode ? args.Skip(1).Where(a => a.StartsWith("--revision=", StringComparison.Ordinal)).ToArray() : [];
        string[] refreshSessions = profileRefreshMode ? args.Skip(1).Where(a => a.StartsWith("--session=", StringComparison.Ordinal)).ToArray() : [];
        string? refreshRevision = refreshRevisions.Length == 1 ? refreshRevisions[0][11..] : null;
        string? refreshSession = refreshSessions.Length == 1 ? refreshSessions[0][10..] : null;
        if (profileRefreshMode && (!Guid.TryParse(refreshRevision, out Guid refreshRevisionId) || refreshRevisionId == Guid.Empty
            || !Guid.TryParse(refreshSession, out Guid refreshSessionId) || refreshSessionId == Guid.Empty
            || args.Skip(1).Any(a => !a.StartsWith("--revision=", StringComparison.Ordinal) && !a.StartsWith("--session=", StringComparison.Ordinal)
                && !(profileApprovalMode && (a.StartsWith("--appearance=", StringComparison.Ordinal) || a.StartsWith("--preview=", StringComparison.Ordinal)))
                && !(a.StartsWith("--", StringComparison.Ordinal) && a.Contains(':') && a.Contains('=')))))
        {
            Console.Error.WriteLine("Use 'style-profile-refresh --revision=<guid> --session=<guid>' followed by configuration switches.");
            return 2;
        }
        bool critiqueResumeMode = args.Length > 0 && args[0] == "critique-resume";
        bool renderResumeMode = args.Length > 0 && args[0] == "render-resume" || critiqueResumeMode;
        string[] renderResumeJobs = renderResumeMode ? args.Skip(1)
            .Where(argument => argument.StartsWith("--job=", StringComparison.Ordinal)).ToArray() : [];
        string[] renderResumeAttempts = renderResumeMode ? args.Skip(1)
            .Where(argument => argument.StartsWith("--failed-attempt=", StringComparison.Ordinal)).ToArray() : [];
        string? renderResumeJob = renderResumeJobs.Length == 1 ? renderResumeJobs[0][6..] : null;
        string? renderResumeAttempt = renderResumeAttempts.Length == 1 ? renderResumeAttempts[0][17..] : null;
        if (renderResumeMode && (renderResumeJobs.Length != 1 || renderResumeAttempts.Length != 1
            || !Guid.TryParse(renderResumeJob, out Guid resumeJobId) || resumeJobId == Guid.Empty
            || !Guid.TryParse(renderResumeAttempt, out Guid resumeAttemptId) || resumeAttemptId == Guid.Empty
            || args.Skip(1).Any(argument => !argument.StartsWith("--job=", StringComparison.Ordinal)
                && !argument.StartsWith("--failed-attempt=", StringComparison.Ordinal)
                && !(argument.StartsWith("--", StringComparison.Ordinal) && argument.Contains(':') && argument.Contains('=')))))
        {
            Console.Error.WriteLine("Use 'render-resume|critique-resume --job=<guid> --failed-attempt=<guid>' followed by configuration switches.");
            return 2;
        }
        string[] completionJobs = completionMode ? args.Skip(1)
            .Where(argument => argument.StartsWith("--job=", StringComparison.Ordinal)).ToArray() : [];
        string? completionJob = completionJobs.Length == 1 ? completionJobs[0][6..] : null;
        if (completionMode && (completionJobs.Length != 1 || !Guid.TryParse(completionJob, out Guid completionId)
            || completionId == Guid.Empty || args.Skip(1).Any(argument => !argument.StartsWith("--job=", StringComparison.Ordinal)
                && !(argument.StartsWith("--", StringComparison.Ordinal) && argument.Contains(':') && argument.Contains('=')))))
        {
            Console.Error.WriteLine("Use 'delivery-complete --job=<guid>' followed by configuration switches.");
            return 2;
        }
        string[] acceptanceJobs = acceptanceMode ? args.Skip(1)
            .Where(argument => argument.StartsWith("--job=", StringComparison.Ordinal)).ToArray() : [];
        string[] acceptanceOutputs = acceptanceMode ? args.Skip(1)
            .Where(argument => argument.StartsWith("--output=", StringComparison.Ordinal)).ToArray() : [];
        string? acceptanceJob = acceptanceJobs.Length == 1 ? acceptanceJobs[0][6..] : null;
        string? acceptanceOutput = acceptanceOutputs.Length == 1 ? acceptanceOutputs[0][9..] : null;
        string? reconciliationReceipt = reconciliationMode
            ? args.Skip(1).SingleOrDefault(argument => argument.StartsWith("--receipt=", StringComparison.Ordinal))?[10..]
            : null;
        string? reconciliationResolution = reconciliationMode
            ? args.Skip(1).SingleOrDefault(argument => argument.StartsWith("--resolution=", StringComparison.Ordinal))?[13..]
            : null;
        string? reconciliationMessage = reconciliationMode
            ? args.Skip(1).SingleOrDefault(argument => argument.StartsWith("--message=", StringComparison.Ordinal))?[10..]
            : null;
        string? reconciliationSha256 = reconciliationMode
            ? args.Skip(1).SingleOrDefault(argument => argument.StartsWith("--sha256=", StringComparison.Ordinal))?[9..]
            : null;
        string? reconciliationSize = reconciliationMode
            ? args.Skip(1).SingleOrDefault(argument => argument.StartsWith("--size=", StringComparison.Ordinal))?[7..]
            : null;
        string? reconciliationReason = reconciliationMode
            ? args.Skip(1).SingleOrDefault(argument => argument.StartsWith("--reason=", StringComparison.Ordinal))?[9..]
            : null;
        if (acceptanceMode && (args.Skip(1).Any(argument =>
                !(argument.StartsWith("--job=", StringComparison.Ordinal)
                  || argument.StartsWith("--output=", StringComparison.Ordinal)
                  || argument.StartsWith("--", StringComparison.Ordinal) && argument.Contains(':') && argument.Contains('=')))
            || acceptanceJobs.Length != 1 || acceptanceOutputs.Length != 1
            || !Guid.TryParse(acceptanceJob, out _) || string.IsNullOrWhiteSpace(acceptanceOutput)))
        {
            Console.Error.WriteLine("Use 'acceptance-evidence --job=<guid> --output=<path>' followed by configuration switches.");
            return 2;
        }
        bool confirmedReconciliation = string.Equals(reconciliationResolution, "confirmed", StringComparison.OrdinalIgnoreCase);
        bool failedReconciliation = string.Equals(reconciliationResolution, "failed", StringComparison.OrdinalIgnoreCase);
        if (reconciliationMode && (!Guid.TryParse(reconciliationReceipt, out _)
            || (!confirmedReconciliation && !failedReconciliation)
            || string.IsNullOrWhiteSpace(reconciliationReason)
            || confirmedReconciliation && (string.IsNullOrWhiteSpace(reconciliationMessage)
                || reconciliationSha256 is not { Length: 64 }
                || !reconciliationSha256.All(Uri.IsHexDigit)
                || !long.TryParse(reconciliationSize, out long parsedSize) || parsedSize <= 0)
            || args.Skip(1).Any(argument => !(argument.StartsWith("--receipt=", StringComparison.Ordinal)
                || argument.StartsWith("--resolution=", StringComparison.Ordinal)
                || argument.StartsWith("--message=", StringComparison.Ordinal)
                || argument.StartsWith("--sha256=", StringComparison.Ordinal)
                || argument.StartsWith("--size=", StringComparison.Ordinal)
                || argument.StartsWith("--reason=", StringComparison.Ordinal)
                || argument.StartsWith("--", StringComparison.Ordinal) && argument.Contains(':') && argument.Contains('=')))))
        {
            Console.Error.WriteLine("Use 'delivery-reconcile --receipt=<guid> --resolution=confirmed|failed --reason=<text> [--message=<id> --sha256=<hash> --size=<bytes>]' followed by configuration switches.");
            return 2;
        }
        if (cleanupMode && args.Skip(1).Any(argument => argument != "--apply"
            && !(argument.StartsWith("--", StringComparison.Ordinal) && argument.Contains('='))))
        {
            Console.Error.WriteLine("Use 'cleanup [--apply]' followed by --Section:Key=value configuration switches.");
            return 2;
        }
        if (!diagnosticMode && !acceptanceMode && !reconciliationMode && !completionMode && !renderResumeMode && !profileRefreshMode && (cleanupMode ? args.Skip(1) : args).Any(argument => !argument.StartsWith("-", StringComparison.Ordinal)))
        {
            Console.Error.WriteLine("Unknown command. Use 'diagnose', 'cleanup [--apply]', 'acceptance-evidence', 'delivery-reconcile', 'delivery-complete', 'render-resume', 'critique-resume' or host configuration switches.");
            return 2;
        }

        string[] hostArgs = diagnosticMode ? []
            : cleanupMode ? args.Skip(1).Where(arg => arg != "--apply").ToArray()
            : acceptanceMode ? args.Skip(1).Where(argument => !argument.StartsWith("--job=", StringComparison.Ordinal)
                && !argument.StartsWith("--output=", StringComparison.Ordinal)).ToArray()
            : reconciliationMode ? args.Skip(1).Where(argument => argument.Contains(':') && argument.Contains('=')).ToArray()
            : completionMode ? args.Skip(1).Where(argument => !argument.StartsWith("--job=", StringComparison.Ordinal)).ToArray()
            : renderResumeMode ? args.Skip(1).Where(argument => argument.Contains(':') && argument.Contains('=')).ToArray()
            : profileRefreshMode ? args.Skip(1).Where(argument => argument.Contains(':') && argument.Contains('=')).ToArray()
            : args;
        HostApplicationBuilder builder = Host.CreateApplicationBuilder(hostArgs);
        string? dotEnvPath = DotEnvLoader.Find(builder.Environment.ContentRootPath);
        if (dotEnvPath is not null)
        {
            DotEnvLoader.Add(builder.Configuration, dotEnvPath);
        }
        ConfigureLogging(builder);
        Authentication.CodexHostServices.AddCodexAuthentication(builder.Services, builder.Configuration,
            Path.GetFullPath(builder.Configuration["Paths:WorkspaceRoot"] ?? builder.Environment.ContentRootPath, builder.Environment.ContentRootPath));
        builder.Services.AddVideoFactoryConfiguration(
            builder.Configuration,
            validateOnStart: !diagnosticMode && !cleanupMode && !acceptanceMode && !reconciliationMode && !completionMode && !renderResumeMode && !profileRefreshMode);
        builder.Services.AddSingleton<IJobSignal, InMemoryJobSignal>();
        builder.Services.AddSingleton<IProcessRunner, SystemProcessRunner>();
        builder.Services.AddSingleton<IStorageBudget>(services =>
        {
            StorageOptions options = services.GetRequiredService<IOptions<StorageOptions>>().Value;
            return new FileSystemStorageBudget(new AvailableDiskSpace(), options.MinimumFreeBytes, options.JobQuotaBytes, BuildWorkspaceRoot(services));
        });
        builder.Services.AddSingleton<IRenderHostAdapter>(services =>
        {
            RemotionOptions remotion = services.GetRequiredService<IOptions<RemotionOptions>>().Value;
            return new RenderHostProcessAdapter(
                services.GetRequiredService<IProcessRunner>(),
                remotion.NodePath,
                Path.GetFullPath(Path.Combine(BuildWorkspaceRoot(services), remotion.RenderHostPath)));
        });
        builder.Services.AddSingleton<IAnalysisService, AnalysisService>();
        builder.Services.AddSingleton<IAnalysisFeatureExtractor>(services =>
        {
            FfmpegOptions ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new FfmpegAnalysisFeatureExtractor(
                services.GetRequiredService<IProcessRunner>(),
                ffmpeg.FfmpegPath,
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes);
        });
        builder.Services.AddSingleton<HttpClient>();
        builder.Services.AddKeyedSingleton<HttpClient>("style-profile-vision", (_, _) => new HttpClient());
        builder.Services.AddSingleton<IEditPlanProvider>(services =>
        {
            AiApiOptions ai = services.GetRequiredService<IOptions<AiApiOptions>>().Value;
            HttpClient client = services.GetRequiredService<HttpClient>();
            return new DeepSeekEditPlanProvider(client, new DeepSeekProviderOptions
            {
                ApiKey = ai.ApiKey,
                BaseAddress = new Uri(ai.BaseAddress),
                Model = ai.Model,
                InputCacheHitPriceUsdPerMillionTokens = ai.InputCacheHitPriceUsdPerMillionTokens,
                InputCacheMissPriceUsdPerMillionTokens = ai.InputCacheMissPriceUsdPerMillionTokens,
                OutputPriceUsdPerMillionTokens = ai.OutputPriceUsdPerMillionTokens,
                MaxOutputTokens = ai.MaxOutputTokens,
                TimeoutSeconds = ai.TimeoutSeconds
            });
        });
        builder.Services.AddSingleton<IStyleVisionProvider>(services =>
        {
            AiApiOptions ai = services.GetRequiredService<IOptions<AiApiOptions>>().Value;
            StyleProfileVisionOptions vision = services
                .GetRequiredService<IOptions<StyleProfileVisionOptions>>().Value;
            return new DeepSeekStyleVisionProvider(
                services.GetRequiredKeyedService<HttpClient>("style-profile-vision"),
                new DeepSeekProviderOptions
                {
                    ApiKey = ai.ApiKey,
                    BaseAddress = new Uri(ai.BaseAddress),
                    Model = vision.Model,
                    InputCacheHitPriceUsdPerMillionTokens = ai.InputCacheHitPriceUsdPerMillionTokens,
                    InputCacheMissPriceUsdPerMillionTokens = ai.InputCacheMissPriceUsdPerMillionTokens,
                    OutputPriceUsdPerMillionTokens = ai.OutputPriceUsdPerMillionTokens,
                    MaxOutputTokens = vision.MaxOutputTokens,
                    TimeoutSeconds = vision.TimeoutSeconds
                });
        });
        builder.Services.AddSingleton<IAudioActivityDetector>(services =>
        {
            FfmpegOptions ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new FfmpegAudioActivityDetector(
                services.GetRequiredService<IProcessRunner>(),
                ffmpeg.FfmpegPath,
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes);
        });
         builder.Services.AddSingleton<ISceneBoundaryDetector>(services =>
        {
            FfmpegOptions ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new FfmpegSceneBoundaryDetector(
                services.GetRequiredService<IProcessRunner>(),
                ffmpeg.FfmpegPath,
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes);
        });
        builder.Services.AddSingleton<IWhisperTranscriber>(services =>
        {
            WhisperOptions whisper = services.GetRequiredService<IOptions<WhisperOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new WhisperProcessTranscriber(
                services.GetRequiredService<IProcessRunner>(),
                whisper.PythonPath,
                Path.GetFullPath(Path.Combine(BuildWorkspaceRoot(services), whisper.WorkerPath)),
                TimeSpan.FromSeconds(timeouts.NormalizeSeconds),
                timeouts.MaxOutputBytes);
        });
        builder.Services.AddSingleton<IMediaProbe>(services =>
        {
            FfmpegOptions options = services
                .GetRequiredService<IOptions<FfmpegOptions>>().Value;
            return new FfprobeMediaProbe(
                services.GetRequiredService<IProcessRunner>(),
                options.FfprobePath);
        });
        builder.Services.AddSingleton<IMediaDecodeVerifier>(services =>
        {
            FfmpegOptions options = services
                .GetRequiredService<IOptions<FfmpegOptions>>().Value;
            return new FfmpegDecodeVerifier(
                services.GetRequiredService<IProcessRunner>(),
                options.FfmpegPath);
        });
         builder.Services.AddSingleton<IOutputAudioQualityAnalyzer>(services =>
             new FfmpegOutputAudioQualityAnalyzer(
                 services.GetRequiredService<IProcessRunner>(),
                 services.GetRequiredService<IOptions<FfmpegOptions>>().Value.FfmpegPath));
         builder.Services.AddSingleton<IOutputQualityAssurance>(services =>
         {
            ProcessTimeoutOptions timeouts = services
                .GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
             return new OutputQualityAssurance(
                 services.GetRequiredService<IMediaProbe>(),
                 services.GetRequiredService<IMediaDecodeVerifier>(),
                 TimeSpan.FromSeconds(timeouts.ProbeSeconds),
                  timeouts.MaxOutputBytes,
                   services.GetRequiredService<IOutputAudioQualityAnalyzer>());
         });
         builder.Services.AddSingleton<IVideoFeatureAnalyzer>(services =>
         {
             FfmpegOptions ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
             ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
             return new FfmpegVideoFeatureAnalyzer(
                 services.GetRequiredService<IProcessRunner>(),
                 ffmpeg.FfmpegPath,
                 TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                 timeouts.MaxOutputBytes);
         });
         builder.Services.AddSingleton<IControlledVideoEncoder>(services =>
         {
             FfmpegOptions options = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
             ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
             return new FfmpegControlledVideoEncoder(services.GetRequiredService<IProcessRunner>(), options.FfmpegPath,
                 TimeSpan.FromSeconds(timeouts.NormalizeSeconds), timeouts.MaxOutputBytes);
         });
        builder.Services.AddSingleton<IMezzanineBuilder>(services =>
        {
            FfmpegOptions options = services
                .GetRequiredService<IOptions<FfmpegOptions>>().Value;
            return new FfmpegMezzanineBuilder(
                services.GetRequiredService<IProcessRunner>(),
                services.GetRequiredService<IMediaProbe>(),
                services.GetRequiredService<IMediaDecodeVerifier>(),
                options.FfmpegPath,
                services.GetRequiredService<IStorageBudget>());
        });
        builder.Services.AddSingleton<IAudioStemBuilder>(services =>
        {
            FfmpegOptions options = services
                .GetRequiredService<IOptions<FfmpegOptions>>().Value;
            return new FfmpegAudioStemBuilder(
                services.GetRequiredService<IProcessRunner>(),
                options.FfmpegPath);
        });
        builder.Services.AddSingleton<SqliteJobWorkQueue>(services =>
            new SqliteJobWorkQueue(BuildConnectionString(services)));
        builder.Services.AddSingleton<IJobWorkQueue>(services => services.GetRequiredService<SqliteJobWorkQueue>());
        builder.Services.AddSingleton<VideoFactory.VideoProduction.Application.Ai.IJobAiWaitStore>(services =>
            services.GetRequiredService<SqliteJobWorkQueue>());
        builder.Services.AddSingleton<VideoFactory.VideoProduction.Application.Ai.IAiOperationStore>(services =>
            new SqliteAiOperationStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IJobStateStore>(services =>
              new SqliteJobStateStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IJobEventStore>(services =>
              new SqliteJobEventStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IJobEventSignal, InMemoryJobEventSignal>();
         builder.Services.AddSingleton<IJobCancellationStore>(services =>
             new SqliteJobCancellationStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IJobCancellationCoordinator, JobCancellationCoordinator>();
        builder.Services.AddSingleton<IJobCreationStore>(services =>
            new SqliteJobCreationStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<IStageAttemptStore>(services =>
            new SqliteStageAttemptStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<IArtifactStore>(services =>
            new SqliteArtifactStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IDeliveryReceiptStore>(services =>
             new SqliteDeliveryReceiptStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IRepeatDeliveryRequestStore>(services =>
             new SqliteRepeatDeliveryRequestStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<IEditPlanRevisionStore>(services =>
            new SqliteEditPlanRevisionStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<IStyleProfileStore>(services =>
            new SqliteStyleProfileStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<IStyleVisionAttemptStore>(services =>
            new SqliteStyleVisionAttemptStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<IStyleVisionApprovalStore>(services =>
            new SqliteStyleVisionApprovalStore(BuildConnectionString(services)));
        builder.Services.AddSingleton<StyleVisionAnalyzer>();
        builder.Services.AddSingleton<IStyleReferenceCvAnalyzer>(services =>
        {
            FfmpegOptions ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
            WhisperOptions python = services.GetRequiredService<IOptions<WhisperOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new PythonStyleReferenceCvAnalyzer(
                services.GetRequiredService<IProcessRunner>(),
                ffmpeg.FfmpegPath,
                python.PythonPath,
                Path.Combine(Path.GetDirectoryName(ResolveWorkspacePath(BuildWorkspaceRoot(services), python.WorkerPath))!,
                    "style-reference-cv-worker.py"),
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes);
        });
        builder.Services.AddSingleton<IStyleReferenceAnalyzer>(services =>
        {
            FfmpegOptions ffmpeg = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new LocalStyleReferenceAnalyzer(
                services.GetRequiredService<IMediaProbe>(),
                services.GetRequiredService<ISceneBoundaryDetector>(),
                services.GetRequiredService<IProcessRunner>(),
                ffmpeg.FfmpegPath,
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes,
                services.GetRequiredService<IAudioActivityDetector>(),
                services.GetRequiredService<IWhisperTranscriber>(),
                services.GetRequiredService<IOutputAudioQualityAnalyzer>(),
                services.GetRequiredService<IStyleReferenceCvAnalyzer>(),
                ffmpeg.FfprobePath);
        });
        builder.Services.AddSingleton<IStyleProfileReferenceSource>(services =>
        {
            StyleProfileVisionOptions options = services
                .GetRequiredService<IOptions<StyleProfileVisionOptions>>().Value;
            return new StyleProfileReferenceSource(
                services.GetRequiredService<IStyleProfileStore>(),
                services.GetRequiredService<IArtifactStore>(),
                BuildWorkspaceRoot(services),
                options.CostLimitUsd,
                options.ConfidenceThresholdFraction);
        });
        builder.Services.AddSingleton<IStyleProfileArtifactPublisher>(services =>
            new StyleProfileArtifactPublisher(
                services.GetRequiredService<IArtifactStore>(),
                BuildWorkspaceRoot(services)));
        builder.Services.AddSingleton<MimicAnalyzerHolder>(services =>
        {
            MimicOptions configured = services.GetRequiredService<IOptions<MimicOptions>>().Value;
            string workspaceRoot = BuildWorkspaceRoot(services);
            string mimicWorkspace = ResolveWorkspacePath(workspaceRoot, configured.WorkspacePath);
            Directory.CreateDirectory(mimicWorkspace);
            return new MimicAnalyzerHolder(new MimicMcpReferenceStyleStructureAnalyzer(new MimicMcpAdapterOptions(
                ResolveNodeExecutablePath(workspaceRoot, configured.NodePath),
                ResolveWorkspacePath(workspaceRoot, configured.ServerEntryPath),
                mimicWorkspace,
                TimeSpan.FromSeconds(configured.DeadlineSeconds),
                TimeSpan.FromSeconds(configured.ShutdownTimeoutSeconds),
                configured.MaxOutputBytes,
                configured.MaxConcurrentSessions,
                TimeSpan.FromSeconds(configured.MaxReferenceDurationSeconds))
                {
                    MaxWorkspaceBytes = configured.MaxWorkspaceBytes,
                    StaleWorkingDirectoryAge = TimeSpan.FromHours(configured.StaleWorkingDirectoryHours)
                }, services.GetRequiredService<IMediaProbe>()));
        });
        builder.Services.AddSingleton<IReferenceStyleStructureAnalyzer>(services =>
            new PersistedReferenceStyleStructureAnalyzer(
                new NonOwningReferenceStyleAnalyzer(
                    services.GetRequiredService<MimicAnalyzerHolder>().Analyzer),
                services.GetRequiredService<IArtifactStore>(),
                new SqliteMimicAnalysisOperationStore(BuildConnectionString(services)),
                BuildWorkspaceRoot(services)));
        builder.Services.AddSingleton<IStyleSimilarityCritique>(services =>
            new StyleSimilarityCritique(
                services.GetRequiredService<IReferenceStyleStructureAnalyzer>(),
                services.GetRequiredService<IArtifactStore>(),
                BuildWorkspaceRoot(services)));
        builder.Services.AddSingleton<CreateStyleProfileUseCase>();
        builder.Services.AddSingleton<ActivateStyleProfileUseCase>();
        builder.Services.AddSingleton<ListStyleProfilesUseCase>();
        builder.Services.AddSingleton<GetActiveStyleProfileUseCase>();
        builder.Services.AddSingleton<StyleVisionApprovalUseCase>();
         builder.Services.AddSingleton<IPlanningAttemptStore>(services =>
             new SqlitePlanningAttemptStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<ICritiqueAttemptStore>(services =>
             new SqliteCritiqueAttemptStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IPlanningApprovalStore>(services =>
             new SqlitePlanningApprovalStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<IVariantChangeStore>(services =>
             new SqliteVariantChangeStore(BuildConnectionString(services)));
         builder.Services.AddSingleton<RequestVariantChangeUseCase>(services =>
             new RequestVariantChangeUseCase(
                 services.GetRequiredService<IVariantChangeStore>(),
                 services.GetRequiredService<IJobSignal>()));
          builder.Services.AddSingleton<IPlanningCostPolicy>(services =>
         {
             PlanningOptions options = services.GetRequiredService<IOptions<PlanningOptions>>().Value;
              return new PlanningCostPolicy(new PlanningCostPolicyOptions(options.JobLimitUsd));
          });
         builder.Services.AddSingleton<IRenderOutputNormalizer>(services =>
         {
             FfmpegOptions options = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
             ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
             return new FfmpegRenderOutputNormalizer(
                 services.GetRequiredService<IProcessRunner>(),
                 options.FfmpegPath,
                 TimeSpan.FromSeconds(timeouts.NormalizeSeconds),
                 timeouts.MaxOutputBytes);
         });
          builder.Services.AddSingleton<EditPlanPlanner>(services =>
              new EditPlanPlanner(
                  services.GetRequiredService<IEditPlanProvider>(),
                  services.GetRequiredService<IPlanningCostPolicy>(),
                  services.GetRequiredService<IEditPlanRevisionStore>(),
                  services.GetRequiredService<IPlanningAttemptStore>(),
                  services.GetRequiredService<IPlanningApprovalStore>()));
          builder.Services.AddSingleton<PlanningApprovalUseCase>(services =>
             new PlanningApprovalUseCase(
                 services.GetRequiredService<IPlanningApprovalStore>(),
                 services.GetRequiredService<IJobStateStore>(),
                  services.GetRequiredService<IJobSignal>()));
         builder.Services.AddSingleton<CancelJobUseCase>(services =>
              new CancelJobUseCase(
                  services.GetRequiredService<IJobCancellationStore>(),
                   services.GetRequiredService<IJobCancellationCoordinator>()));
         builder.Services.AddSingleton<IRepeatDeliveryArtifactSource>(services =>
             new RepeatDeliveryArtifactSource(
                 services.GetRequiredService<IArtifactStore>(),
                 BuildWorkspaceRoot(services)));
         builder.Services.AddSingleton<RepeatDeliveryUseCase>(services =>
             new RepeatDeliveryUseCase(
                 services.GetRequiredService<IJobStateStore>(),
                 services.GetRequiredService<IRepeatDeliveryArtifactSource>(),
                 services.GetRequiredService<IVideoDelivery>(),
                 services.GetRequiredService<IRepeatDeliveryRequestStore>(),
                 services.GetRequiredService<IDeliveryReceiptStore>()));
        builder.Services.AddSingleton<ILocalArtifactStorage>(services =>
            new LocalArtifactStorage(BuildWorkspaceRoot(services)));
        builder.Services.AddSingleton<IAnalysisArtifactPublisher, AnalysisArtifactPublisher>();
        builder.Services.AddSingleton<TelegramBotClient>(services =>
            new TelegramBotClient(
                services.GetRequiredService<IOptions<TelegramOptions>>().Value.BotToken));
        builder.Services.AddSingleton<ITelegramIntakeStore>(services =>
            new SqliteTelegramIntakeStore(BuildConnectionString(services)));
        builder.Services.AddHostedService(services =>
            new TelegramIntakeRecoveryService(
                services.GetRequiredService<ITelegramIntakeStore>(),
                BuildWorkspaceRoot(services),
                services.GetRequiredService<ILogger<TelegramIntakeRecoveryService>>()));
        builder.Services.AddSingleton<ITelegramFileDownloader>(services =>
            new TelegramFileDownloader(
                services.GetRequiredService<TelegramBotClient>(),
                BuildWorkspaceRoot(services),
                services.GetRequiredService<IStorageBudget>(),
                services.GetRequiredService<IMediaProbe>(),
                new MediaInputProfile
                {
                    MaxFileBytes = services.GetRequiredService<IOptions<LimitsOptions>>().Value.MaxInputFileBytes,
                    MaxDurationSeconds = services.GetRequiredService<IOptions<LimitsOptions>>().Value.MaxInputDurationSeconds
                }));
         builder.Services.AddSingleton<ITelegramResponder, TelegramBotResponder>();
         builder.Services.AddSingleton<TelegramJobNotificationService>(services =>
             new TelegramJobNotificationService(
                 services.GetRequiredService<IOptions<TelegramOptions>>().Value,
                 services.GetRequiredService<IJobStateStore>(),
                 services.GetRequiredService<ITelegramResponder>()));
         builder.Services.AddSingleton<IVideoDelivery, TelegramVideoDelivery>();
        builder.Services.AddSingleton(services => new TelegramUpdateHandler(
            services.GetRequiredService<IOptions<TelegramOptions>>().Value,
            services.GetRequiredService<IOptions<LimitsOptions>>().Value,
            services.GetRequiredService<ITelegramFileDownloader>(),
            services.GetRequiredService<IArtifactStore>(),
              services.GetRequiredService<ITelegramIntakeStore>(),
             services.GetRequiredService<ITelegramResponder>(),
               services.GetRequiredService<ILogger<TelegramUpdateHandler>>(),
               services.GetRequiredService<PlanningApprovalUseCase>(),
                services.GetRequiredService<CancelJobUseCase>(),
                 services.GetRequiredService<RepeatDeliveryUseCase>(),
                 services.GetRequiredService<IJobSignal>(),
                  BuildWorkspaceRoot(services),
                  services.GetRequiredService<RequestVariantChangeUseCase>(),
                  services.GetRequiredService<IJobStateStore>(),
                   services.GetRequiredService<IStyleProfileStore>(),
                   services.GetRequiredService<StyleVisionApprovalUseCase>()));
         builder.Services.AddHostedService<TelegramPollingService>();
         builder.Services.AddHostedService<TelegramJobNotificationWorker>();
         builder.Services.AddHostedService<StyleProfileCreationWorker>();
        builder.Services.AddSingleton<PreparationStageExecutor>(services =>
        {
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            LimitsOptions limits = services.GetRequiredService<IOptions<LimitsOptions>>().Value;
            return new PreparationStageExecutor(
                services.GetRequiredService<IArtifactStore>(),
                services.GetRequiredService<IMediaProbe>(),
                services.GetRequiredService<IMezzanineBuilder>(),
                services.GetRequiredService<IMediaDecodeVerifier>(),
                BuildWorkspaceRoot(services),
                new MediaInputProfile { MaxFileBytes = limits.MaxInputFileBytes, MaxDurationSeconds = limits.MaxInputDurationSeconds },
                TimeSpan.FromSeconds(timeouts.ProbeSeconds),
                TimeSpan.FromSeconds(timeouts.NormalizeSeconds),
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes,
                services.GetRequiredService<IStorageBudget>());
        });
         builder.Services.AddSingleton<AnalysisStageExecutor>(services =>
            new AnalysisStageExecutor(
                services.GetRequiredService<IAnalysisService>(),
                services.GetRequiredService<IAnalysisArtifactPublisher>(),
                 services.GetRequiredService<IArtifactStore>(),
                 BuildWorkspaceRoot(services)));
         builder.Services.AddSingleton<PlanningStageExecutor>(services =>
         {
             PlanningOptions options = services.GetRequiredService<IOptions<PlanningOptions>>().Value;
             return new PlanningStageExecutor(
                 services.GetRequiredService<EditPlanPlanner>(),
                 services.GetRequiredService<IArtifactStore>(),
                 BuildWorkspaceRoot(services),
                 options.JobLimitUsd);
         });
         builder.Services.AddSingleton<RenderingStageExecutor>(services =>
            new RenderingStageExecutor(
                services.GetRequiredService<IEditPlanRevisionStore>(),
                services.GetRequiredService<IArtifactStore>(),
                 services.GetRequiredService<IRenderHostAdapter>(),
                 services.GetRequiredService<IAudioStemBuilder>(),
                 services.GetRequiredService<IRenderOutputNormalizer>(),
                 services.GetRequiredService<IMediaProbe>(),
                 BuildWorkspaceRoot(services),
                 TimeSpan.FromSeconds(services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value.RenderSeconds),
                 services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value.MaxOutputBytes,
                 services.GetRequiredService<IOptions<OutputQualityOptions>>().Value.MaxTelegramBytes,
                 services.GetRequiredService<IOptions<AudioNormalizationOptions>>().Value.SampleRate,
                services.GetRequiredService<IOptions<AudioNormalizationOptions>>().Value.ChannelLayout,
                 services.GetRequiredService<IOptions<AudioNormalizationOptions>>().Value.LoudnessLufs,
                  services.GetRequiredService<IOptions<AudioNormalizationOptions>>().Value.TruePeakDbtp,
                  new OutputEncodingProfile(
                      services.GetRequiredService<IOptions<OutputQualityOptions>>().Value.VideoBitrateBitsPerSecond,
                      services.GetRequiredService<IOptions<OutputQualityOptions>>().Value.AudioBitrateBitsPerSecond,
                      services.GetRequiredService<IOptions<OutputQualityOptions>>().Value.ContainerReserveBytes),
                  services.GetRequiredService<IStorageBudget>()));
        builder.Services.AddSingleton<VerificationStageExecutor>(services =>
        {
            OutputQualityOptions options = services.GetRequiredService<IOptions<OutputQualityOptions>>().Value;
            return new VerificationStageExecutor(
                services.GetRequiredService<IEditPlanRevisionStore>(),
                services.GetRequiredService<IArtifactStore>(),
                services.GetRequiredService<IOutputQualityAssurance>(),
                BuildWorkspaceRoot(services),
                new OutputQualityOptionsProfile(
                    options.ExpectedWidth,
                    options.ExpectedHeight,
                    options.DurationToleranceFrames,
                    options.RequireAudio,
                    string.IsNullOrWhiteSpace(options.ExpectedPixelFormat) ? null : options.ExpectedPixelFormat,
                    options.MaxTelegramBytes));
        });
        builder.Services.AddSingleton<IRenderedMediaObserver>(services =>
        {
            CriticOptions critic = services.GetRequiredService<IOptions<CriticOptions>>().Value;
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            return new FfmpegRenderedMediaObserver(
                services.GetRequiredService<IProcessRunner>(),
                services.GetRequiredService<IOptions<FfmpegOptions>>().Value.FfmpegPath,
                TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                timeouts.MaxOutputBytes,
                critic.BlackMinimumDurationMilliseconds,
                minimumFreezeDurationMilliseconds: critic.FreezeMinimumDurationMilliseconds);
        });
        builder.Services.AddSingleton<ICritiqueAnalysisSource>(services =>
            new ArtifactCritiqueAnalysisSource(
                services.GetRequiredService<IArtifactStore>(),
                BuildWorkspaceRoot(services)));
        builder.Services.AddSingleton<CritiqueStageExecutor>(services =>
        {
            ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
            AudioNormalizationOptions audio = services.GetRequiredService<IOptions<AudioNormalizationOptions>>().Value;
            return
            new CritiqueStageExecutor(
                services.GetRequiredService<IEditPlanRevisionStore>(),
                services.GetRequiredService<IArtifactStore>(),
                services.GetRequiredService<IRenderedMediaObserver>(),
                BuildWorkspaceRoot(services),
                services.GetRequiredService<IOptions<CriticOptions>>().Value.MaxRemounts,
                services.GetRequiredService<ICritiqueAnalysisSource>(),
                services.GetRequiredService<ICritiqueAttemptStore>(),
                services.GetRequiredService<IOutputAudioQualityAnalyzer>(),
                 (decimal)audio.TruePeakDbtp,
                 TimeSpan.FromSeconds(timeouts.DecodeSeconds),
                 timeouts.MaxOutputBytes,
                 services.GetRequiredService<IStyleSimilarityCritique>());
        });
         builder.Services.AddSingleton<PackagingStageExecutor>(services =>
         {
             OutputQualityOptions options = services.GetRequiredService<IOptions<OutputQualityOptions>>().Value;
             ProcessTimeoutOptions timeouts = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
             return new PackagingStageExecutor(
                 services.GetRequiredService<IArtifactStore>(),
                 BuildWorkspaceRoot(services),
                 options.MaxTelegramBytes,
                 services.GetRequiredService<IStorageBudget>(),
                 services.GetRequiredService<IControlledVideoEncoder>(),
                 services.GetRequiredService<IEditPlanRevisionStore>(),
                 services.GetRequiredService<IOutputQualityAssurance>(),
                 new OutputQualityOptionsProfile(options.ExpectedWidth, options.ExpectedHeight, options.DurationToleranceFrames,
                     options.RequireAudio, string.IsNullOrWhiteSpace(options.ExpectedPixelFormat) ? null : options.ExpectedPixelFormat,
                     options.MaxTelegramBytes),
                  options.MaxDeliveryEncodeAttempts, options.DeliveryEncodeVideoBitrateBitsPerSecond,
                  options.DeliveryEncodeAudioBitrateBitsPerSecond,
                  services.GetRequiredService<ICritiqueAttemptStore>());
         });
        builder.Services.AddSingleton<DeliveryStageExecutor>(services =>
        {
            TelegramOptions telegram = services.GetRequiredService<IOptions<TelegramOptions>>().Value;
            return new DeliveryStageExecutor(
                services.GetRequiredService<IArtifactStore>(),
                services.GetRequiredService<IVideoDelivery>(),
                services.GetRequiredService<IDeliveryReceiptStore>(),
                BuildWorkspaceRoot(services),
                telegram.AllowedUserId,
                services.GetRequiredService<IEditPlanRevisionStore>());
        });
        builder.Services.AddSingleton<IJobStageExecutor>(services =>
            new ProductionStageExecutor(
                 services.GetRequiredService<PreparationStageExecutor>(),
                 services.GetRequiredService<AnalysisStageExecutor>(),
                 services.GetRequiredService<PlanningStageExecutor>(),
                  services.GetRequiredService<RenderingStageExecutor>(),
                 services.GetRequiredService<CritiqueStageExecutor>(),
                 services.GetRequiredService<VerificationStageExecutor>(),
                 services.GetRequiredService<PackagingStageExecutor>(),
                 services.GetRequiredService<DeliveryStageExecutor>()));
        builder.Services.AddSingleton<SequentialJobProcessor>();
        builder.Services.AddHostedService<SequentialJobWorker>();
        builder.Services.AddSingleton(serviceProvider =>
        {
            IHostEnvironment environment = serviceProvider.GetRequiredService<IHostEnvironment>();
            return new EnvironmentDiagnostic(
                builder.Configuration,
                environment.ContentRootPath,
                serviceProvider.GetRequiredService<IProcessRunner>());
        });

        using IHost host = builder.Build();
        ILogger logger = host.Services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("VideoFactory.Startup");

        if (diagnosticMode)
        {
              return await RunDiagnosticsAsync(host.Services, logger, cancellationToken);
        }

        if (profileRefreshMode)
        {
            try
            {
                StorageOptions storage = host.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
                string database = Path.Combine(BuildWorkspaceRoot(host.Services), storage.DataRoot, storage.DatabaseFileName);
                if (!File.Exists(database)) return 1;
                long owner = host.Services.GetRequiredService<IOptions<TelegramOptions>>().Value.AllowedUserId;
                if (profileApprovalMode)
                {
                    string appearancePath = appearanceFiles[0][13..];
                    if (new FileInfo(appearancePath).Length > 65_536) return 2;
                    await using FileStream appearanceStream = File.OpenRead(appearancePath);
                    var appearance = await JsonSerializer.DeserializeAsync<VideoFactory.VideoProduction.Domain.StyleProfiles.CaptionAppearance>(
                        appearanceStream, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                        { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }, cancellationToken);
                    if (appearance is null) return 2;
                    await using FileStream previewStream = File.OpenRead(previewFiles[0][10..]);
                    string hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(previewStream, cancellationToken));
                    ApproveCaptionAppearanceUseCase approve = new(host.Services.GetRequiredService<IStyleProfileStore>(),
                        host.Services.GetRequiredService<IStyleProfileArtifactPublisher>());
                    var approval = await approve.ExecuteAsync(Guid.Parse(refreshSession!), owner,
                        new VideoFactory.VideoProduction.Domain.StyleProfiles.StyleProfileRevisionId(Guid.Parse(refreshRevision!)),
                        appearance, hash, cancellationToken);
                    logger.LogInformation("Caption approval session={SessionId} status={Status} code={ErrorCode}: {Diagnostic}",
                        refreshSession, approval.GetType().Name, (approval as PublishStyleProfileRevisionResult.Rejected)?.Code,
                        (approval as PublishStyleProfileRevisionResult.Rejected)?.Message);
                    return approval is PublishStyleProfileRevisionResult.Created or PublishStyleProfileRevisionResult.Existing ? 0 : 1;
                }
                RequestStyleProfileRevisionUseCase refresh = new(host.Services.GetRequiredService<IStyleProfileStore>());
                var result = await refresh.ExecuteAsync(Guid.Parse(refreshSession!), owner, owner,
                    new VideoFactory.VideoProduction.Domain.StyleProfiles.StyleProfileRevisionId(Guid.Parse(refreshRevision!)), cancellationToken);
                logger.LogInformation("Style revision request session={SessionId} revision={RevisionId} status={Status} code={ErrorCode}",
                    refreshSession, refreshRevision, result.GetType().Name, (result as StartStyleProfileIntakeResult.Rejected)?.Code);
                return result is StartStyleProfileIntakeResult.Started or StartStyleProfileIntakeResult.Existing ? 0 : 1;
            }
            catch (OptionsValidationException) { return 2; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                logger.LogError("Style revision input failed: {ErrorType}", exception.GetType().Name);
                return 2;
            }
            catch (Microsoft.Data.Sqlite.SqliteException exception)
            {
                logger.LogError("Style revision request failed with SQLite code {Code}", exception.SqliteExtendedErrorCode);
                return 1;
            }
        }

        if (renderResumeMode)
        {
            ProductionStage resumeStage = critiqueResumeMode ? ProductionStage.Critique : ProductionStage.Rendering;
            try
            {
                StorageOptions storage = host.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
                string database = Path.Combine(BuildWorkspaceRoot(host.Services), storage.DataRoot, storage.DatabaseFileName);
                if (!File.Exists(database))
                {
                    logger.LogError("Render resume requires an existing migrated database.");
                    return 1;
                }
                JobId jobId = new(Guid.Parse(renderResumeJob!));
                ResumeRenderingUseCase resume = new(
                    host.Services.GetRequiredService<IJobStateStore>(),
                    host.Services.GetRequiredService<IEditPlanRevisionStore>(),
                    host.Services.GetRequiredService<IStageAttemptStore>(), resumeStage);
                RenderResumeResult result = await resume.ExecuteAsync(jobId, Guid.Parse(renderResumeAttempt!), cancellationToken);
                logger.LogInformation("Stage resume jobId={JobId} stage={Stage} result={Status} code={ErrorCode}: {Diagnostic}",
                    jobId, resumeStage, result.Status, result.ErrorCode, result.ErrorMessage);
                return result.Status == RenderResumeStatus.Rejected ? 1 : 0;
            }
            catch (OptionsValidationException) { return 2; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException or JsonException or InvalidOperationException)
            {
                logger.LogError("Stage resume jobId={JobId} stage={Stage} failed: {ErrorType}", renderResumeJob, resumeStage, exception.GetType().Name);
                return 1;
            }
        }

        if (completionMode)
        {
            try
            {
                StorageOptions storage = host.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
                string database = Path.Combine(BuildWorkspaceRoot(host.Services), storage.DataRoot, storage.DatabaseFileName);
                if (!File.Exists(database))
                {
                    logger.LogError("Delivery completion requires an existing migrated database.");
                    return 1;
                }
                RecoverDeliveredJobUseCase recovery = new(
                    host.Services.GetRequiredService<IJobStateStore>(),
                    host.Services.GetRequiredService<IRepeatDeliveryArtifactSource>(),
                    host.Services.GetRequiredService<IDeliveryReceiptStore>());
                DeliveryRecoveryResult result = await recovery.ExecuteAsync(new JobId(Guid.Parse(completionJob!)), cancellationToken);
                logger.LogInformation("Delivery completion result: {Status}, code={ErrorCode}", result.Status, result.ErrorCode);
                return result.Status == DeliveryRecoveryStatus.Rejected ? 1 : 0;
            }
            catch (OptionsValidationException) { return 2; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                logger.LogError("Delivery completion failed: {ErrorType}", exception.GetType().Name);
                return 1;
            }
        }

        if (acceptanceMode)
        {
            return await RunAcceptanceEvidenceAsync(
                host.Services,
                new JobId(Guid.Parse(acceptanceJob!)),
                acceptanceOutput!,
                cancellationToken);
        }

        if (reconciliationMode)
        {
            return await RunDeliveryReconciliationAsync(
                host.Services,
                new DeliveryReconciliation(
                    Guid.Parse(reconciliationReceipt!),
                    confirmedReconciliation
                        ? DeliveryReconciliationResolution.Confirmed
                        : DeliveryReconciliationResolution.Failed,
                    reconciliationMessage,
                    reconciliationSha256,
                    long.TryParse(reconciliationSize, out long size) ? size : null,
                    reconciliationReason!),
                logger,
                cancellationToken);
        }

        if (cleanupMode)
        {
            try
            {
                StorageOptions storage = host.Services.GetRequiredService<IOptions<StorageOptions>>().Value;
                string root = BuildWorkspaceRoot(host.Services);
                string database = Path.Combine(root, storage.DataRoot, storage.DatabaseFileName);
                if (!File.Exists(database))
                {
                    logger.LogError("Cleanup requires an existing migrated database.");
                    return 1;
                }
                IJobCleanup cleanup = new SqliteJobCleanup(BuildConnectionString(host.Services), root,
                    storage.CompletedJobRetentionDays, TimeProvider.System);
                CleanupReport report = await cleanup.RunAsync(args.Contains("--apply", StringComparer.Ordinal), cancellationToken);
                logger.LogInformation("Cleanup: apply={Apply}, candidates={Candidates}, deleted={Deleted}, errors={Errors}, freedBytes={FreedBytes}",
                    args.Contains("--apply", StringComparer.Ordinal), report.Candidates, report.Deleted, report.Errors, report.FreedBytes);
                return report.Errors == 0 ? 0 : 1;
            }
            catch (OptionsValidationException) { return 2; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                logger.LogError("Cleanup failed: {ErrorType}", exception.GetType().Name);
                return 1;
            }
        }

        try
        {
            ValidateConfiguration(host.Services);
            await InitializeStorageAsync(host.Services, cancellationToken);
            await host.RunAsync(cancellationToken);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (OptionsValidationException exception)
        {
            foreach (string failure in exception.Failures)
            {
                logger.LogCritical("Invalid configuration: {Failure}", failure);
            }

            return 2;
        }
    }

    private static void ValidateConfiguration(IServiceProvider services)
    {
        _ = services.GetRequiredService<IOptions<TelegramOptions>>().Value;
        _ = services.GetRequiredService<IOptions<PathsOptions>>().Value;
        _ = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        _ = services.GetRequiredService<IOptions<LimitsOptions>>().Value;
        _ = services.GetRequiredService<IOptions<WorkerOptions>>().Value;
        _ = services.GetRequiredService<IOptions<FfmpegOptions>>().Value;
        _ = services.GetRequiredService<IOptions<WhisperOptions>>().Value;
        _ = services.GetRequiredService<IOptions<RemotionOptions>>().Value;
        _ = services.GetRequiredService<IOptions<AudioNormalizationOptions>>().Value;
         _ = services.GetRequiredService<IOptions<AiApiOptions>>().Value;
         _ = services.GetRequiredService<IOptions<PlanningOptions>>().Value;
         _ = services.GetRequiredService<IOptions<StyleProfileVisionOptions>>().Value;
         _ = services.GetRequiredService<IOptions<MimicOptions>>().Value;
        _ = services.GetRequiredService<IOptions<ProcessTimeoutOptions>>().Value;
    }

    private static string ResolveWorkspacePath(string workspaceRoot, string configuredPath) =>
        Path.GetFullPath(Path.IsPathFullyQualified(configuredPath)
            ? configuredPath
            : Path.Combine(workspaceRoot, configuredPath));

    private static string ResolveNodeExecutablePath(string workspaceRoot, string configuredPath)
    {
        if (string.Equals(configuredPath, "node.exe", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                         .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.GetFullPath(Path.Combine(directory.Trim(), "node.exe"));
                if (File.Exists(candidate)) return candidate;
            }
        }
        return ResolveWorkspacePath(workspaceRoot, configuredPath);
    }

    private static async Task InitializeStorageAsync(
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        PathsOptions paths = services.GetRequiredService<IOptions<PathsOptions>>().Value;
        StorageOptions storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        IHostEnvironment environment = services.GetRequiredService<IHostEnvironment>();
        string workspaceRoot = Path.GetFullPath(
            Path.Combine(environment.ContentRootPath, paths.WorkspaceRoot));
        string dataRoot = Path.GetFullPath(Path.Combine(workspaceRoot, storage.DataRoot));
        Directory.CreateDirectory(dataRoot);
        string databasePath = Path.Combine(dataRoot, storage.DatabaseFileName);
        string connectionString = $"Data Source={databasePath};Cache=Shared";
        await new SqliteMigrationRunner(connectionString).InitializeAsync(cancellationToken);
    }

    private static string BuildConnectionString(IServiceProvider services)
    {
        StorageOptions storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
        string workspaceRoot = BuildWorkspaceRoot(services);
        string dataRoot = Path.GetFullPath(Path.Combine(workspaceRoot, storage.DataRoot));
        return $"Data Source={Path.Combine(dataRoot, storage.DatabaseFileName)};Cache=Shared";
    }

    private static string BuildWorkspaceRoot(IServiceProvider services)
    {
        PathsOptions paths = services.GetRequiredService<IOptions<PathsOptions>>().Value;
        IHostEnvironment environment = services.GetRequiredService<IHostEnvironment>();
        return Path.GetFullPath(Path.Combine(environment.ContentRootPath, paths.WorkspaceRoot));
    }

    private static async Task<int> RunDiagnosticsAsync(
        IServiceProvider services,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        EnvironmentDiagnostic diagnostic = services.GetRequiredService<EnvironmentDiagnostic>();
        using IDisposable scope = PipelineLogScope.Begin(logger, stage: "diagnostics");
         DiagnosticReport report = await diagnostic.RunAsync(cancellationToken);

        foreach (DiagnosticCheck check in report.Checks)
        {
            LogDiagnosticCheck(logger, check);
        }

        logger.LogInformation(
            "Environment diagnostics completed with {FailedCount} failed checks and {WarningCount} warnings",
            report.Checks.Count(check => check.Status == DiagnosticStatus.Failed),
            report.Checks.Count(check => check.Status == DiagnosticStatus.Warning));

        return report.IsSuccessful ? 0 : 1;
    }

    private static async Task<int> RunAcceptanceEvidenceAsync(
        IServiceProvider services,
        JobId jobId,
        string outputPath,
        CancellationToken cancellationToken)
    {
        try
        {
            StorageOptions storage = services.GetRequiredService<IOptions<StorageOptions>>().Value;
            string root = BuildWorkspaceRoot(services);
            string database = Path.Combine(root, storage.DataRoot, storage.DatabaseFileName);
            AcceptanceEvidenceCollector collector = new(
                new SqliteAcceptanceEvidenceSource(database, root));
            AcceptanceEvidenceReport report = await collector.CollectAsync(jobId, cancellationToken);
            string fullOutputPath = Path.GetFullPath(outputPath);
            string? parent = Path.GetDirectoryName(fullOutputPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            string json = JsonSerializer.Serialize(new
            {
                schemaVersion = report.SchemaVersion,
                jobId = report.JobId.ToString(),
                outcome = report.Outcome.ToString(),
                variantId = report.VariantId,
                approvedRevisionId = report.ApprovedRevisionId,
                planHash = report.PlanHash,
                recomputedPlanHash = report.RecomputedPlanHash,
                auditHash = report.AuditHash,
                recomputedAuditHash = report.RecomputedAuditHash,
                skillIds = report.SkillIds,
                sourceCount = report.SourceCount,
                sourceMode = report.SourceMode == AcceptanceSourceMode.SingleSource ? "single-source" : "multi-source",
                deliveryOutcome = report.DeliveryOutcome.ToString(),
                successfulDeliveryCount = report.SuccessfulDeliveryCount,
                uploadedSha256 = report.UploadedSha256,
                uploadedSizeBytes = report.UploadedSizeBytes,
                actualCostUsd = report.ActualCostUsd,
                artifacts = report.Artifacts.Select(artifact => new
                {
                    artifact.ArtifactType,
                    artifact.ArtifactId,
                    artifact.StoredSha256,
                    artifact.StoredSizeBytes,
                    artifact.Exists,
                    artifact.ActualSha256,
                    artifact.ActualSizeBytes
                }),
                checks = report.Checks
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            await File.WriteAllTextAsync(fullOutputPath, json, cancellationToken);
            return report.Outcome switch
            {
                AcceptanceEvidenceOutcome.Passed => 0,
                AcceptanceEvidenceOutcome.InProgress => 3,
                _ => 1
            };
        }
        catch (OptionsValidationException)
        {
            return 2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Acceptance evidence failed: {exception.GetType().Name}");
            return 1;
        }
    }

    private static void LogDiagnosticCheck(ILogger logger, DiagnosticCheck check)
    {
        LogLevel level = check.Status switch
        {
            DiagnosticStatus.Passed => LogLevel.Information,
            DiagnosticStatus.Warning => LogLevel.Warning,
            DiagnosticStatus.Failed => LogLevel.Error,
            _ => throw new ArgumentOutOfRangeException(nameof(check), check.Status, "Unknown diagnostic status.")
        };

        logger.Log(
            level,
            "Environment check {CheckName} has status {Status}: {DiagnosticMessage}",
            check.Name,
            check.Status,
            check.Message);
    }

    private static void ConfigureLogging(HostApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(options =>
        {
            options.IncludeScopes = true;
            options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffK";
            options.UseUtcTimestamp = true;
        });
    }

    private sealed class MimicAnalyzerHolder(MimicMcpReferenceStyleStructureAnalyzer analyzer) : IDisposable
    {
        public MimicMcpReferenceStyleStructureAnalyzer Analyzer { get; } = analyzer;

        public void Dispose() => Analyzer.Dispose();
    }

    private sealed class NonOwningReferenceStyleAnalyzer(IReferenceStyleStructureAnalyzer inner)
        : IReferenceStyleStructureAnalyzer
    {
        public Task<ReferenceStyleStructureResult> AnalyzeAsync(
            ReferenceStyleStructureRequest request,
            CancellationToken cancellationToken) =>
            inner.AnalyzeAsync(request, cancellationToken);
    }

    private static async Task<int> RunDeliveryReconciliationAsync(
        IServiceProvider services,
        DeliveryReconciliation reconciliation,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string connectionString = BuildConnectionString(services);
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString);
        if (!File.Exists(builder.DataSource))
        {
            logger.LogError("Delivery reconciliation requires an existing migrated database.");
            return 1;
        }

        DeliveryReconciliationResult result = await new SqliteDeliveryReceiptStore(connectionString)
            .ReconcileAsync(reconciliation, cancellationToken);
        logger.LogInformation(
            "Delivery reconciliation completed for {ReceiptId} with {Result}",
            reconciliation.ReceiptId,
            result);
        return result == DeliveryReconciliationResult.Reconciled ? 0
            : result == DeliveryReconciliationResult.InvalidEvidence ? 2 : 1;
    }
}
