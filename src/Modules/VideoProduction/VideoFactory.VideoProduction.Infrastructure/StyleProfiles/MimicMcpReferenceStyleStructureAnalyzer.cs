using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Domain.Media;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Проверяет и вызывает единственный разрешённый инструмент закреплённого Mimic MCP server.</summary>
public sealed class MimicMcpReferenceStyleStructureAnalyzer : IReferenceStyleStructureAnalyzer, IDisposable
{
    private const string ToolName = "analyze_reference";
    internal const string ExpectedServerVersion = "0.4.0";
    internal const string ExpectedCommitSha = "25d1e8f7b8a2f98f960aca376d1ec2290a6e9db0";
    internal const string ExpectedSchemaSha256 = "cba68e7557b43bff16485a1a14f326328decabaa811f55b3d6dd025e6d3eb265";
    internal const string ExpectedPackageTreeSha256 = "e165433e710f1bf1b62ec5eb41201d900f3b81919d073245641212f10d6bdba8";
    private readonly MimicMcpAdapterOptions options;
    private readonly IMimicMcpSessionFactory sessionFactory;
    private readonly SemaphoreSlim sessionSlots;
    private readonly bool verifyPackageIntegrity;
    private readonly IMediaProbe? mediaProbe;

    /// <summary>Создаёт ограниченный Mimic MCP adapter с production session factory.</summary>
    /// <param name="options">Доверенная конфигурация запуска; <see langword="null" /> недопустима.</param>
    /// <param name="mediaProbe">Проверка фактических потоков и длительности до запуска Mimic; <see langword="null" /> недопустим.</param>
    public MimicMcpReferenceStyleStructureAnalyzer(MimicMcpAdapterOptions options, IMediaProbe mediaProbe)
        : this(options, new SdkMimicMcpSessionFactory(options), verifyPackageIntegrity: true,
            mediaProbe: mediaProbe ?? throw new ArgumentNullException(nameof(mediaProbe)))
    {
    }

    internal MimicMcpReferenceStyleStructureAnalyzer(
        MimicMcpAdapterOptions options,
        IMimicMcpSessionFactory sessionFactory,
        bool verifyPackageIntegrity = false,
        IMediaProbe? mediaProbe = null)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        this.verifyPackageIntegrity = verifyPackageIntegrity;
        this.mediaProbe = mediaProbe;
        if (options.Deadline <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.ShutdownTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.ShutdownTimeout >= options.Deadline) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxConcurrentSessions <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxReferenceDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxWorkspaceBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.StaleWorkingDirectoryAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        sessionSlots = new SemaphoreSlim(options.MaxConcurrentSessions, options.MaxConcurrentSessions);
    }

    /// <inheritdoc />
    public async Task<ReferenceStyleStructureResult> AnalyzeAsync(
        ReferenceStyleStructureRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        long startedAt = Stopwatch.GetTimestamp();
        if (!TryValidatePaths(request.FilePath, out string validationCode, out string pathError))
            return Failed(validationCode, pathError);
        try
        {
            CleanupStaleWorkingDirectories();
            if (IsWorkspaceOverBudget())
                return Failed(
                    "analysis.mimic_workspace_budget_exceeded",
                    $"Mimic workspace exceeds the configured {options.MaxWorkspaceBytes} byte limit.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            return Failed("analysis.mimic_workspace_invalid", exception.Message);
        }
        using var deadline = new CancellationTokenSource(options.Deadline - options.ShutdownTimeout);
        using var budgetExceeded = new CancellationTokenSource();
        using var monitorStop = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token, budgetExceeded.Token);
        Task? monitor = null;
        bool entered = false;
        bool toolCallStarted = false;
        string? workingDirectory = null;
        try
        {
            MediaMetadata? probedMetadata = null;
            if (mediaProbe is not null)
            {
                MediaProbeResult probe = await mediaProbe.ProbeAsync(
                    new ProbeRequest(request.FilePath, options.Deadline - options.ShutdownTimeout, 65_536), linked.Token);
                if (!probe.IsSuccess)
                    return Failed(probe.ErrorCode ?? "analysis.mimic_probe_failed", probe.ErrorMessage ?? "Reference media probe failed.");
                if (probe.Metadata!.DurationMicroseconds > options.MaxReferenceDuration.Ticks / 10)
                    return Failed("analysis.mimic_duration_limit", "Reference duration exceeds the configured limit before Mimic startup.");
                if (probe.Metadata.VideoStreams.Length == 0)
                    return Failed("analysis.mimic_video_missing", "Reference does not contain a video stream.");
                probedMetadata = probe.Metadata;
            }
            await using FileStream referenceStream = new(
                request.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            string referenceSha256 = Convert.ToHexStringLower(
                await SHA256.HashDataAsync(referenceStream, linked.Token));
            if (request.ReferenceSha256 is not null
                && (!IsSha256(request.ReferenceSha256)
                    || !string.Equals(referenceSha256, request.ReferenceSha256, StringComparison.Ordinal)))
                return Failed("analysis.mimic_reference_hash_mismatch", "Reference bytes do not match the verified SHA-256.");
            await sessionSlots.WaitAsync(linked.Token);
            entered = true;
            workingDirectory = CreateWorkingDirectory();
            monitor = MonitorWorkspaceAsync(budgetExceeded, monitorStop.Token);
            await using IMimicMcpSession session = await sessionFactory.CreateAsync(workingDirectory, linked.Token);
            if (!string.Equals(session.ServerVersion, ExpectedServerVersion, StringComparison.Ordinal))
                return Failed("analysis.mimic_version_mismatch", $"Expected Mimic {ExpectedServerVersion}, received {session.ServerVersion ?? "unknown"}.");

            IReadOnlyList<MimicMcpTool> tools = await session.ListToolsAsync(linked.Token);
            MimicMcpTool? tool = tools.SingleOrDefault(candidate =>
                string.Equals(candidate.Name, ToolName, StringComparison.Ordinal));
            if (tool is null)
                return Failed("analysis.mimic_tool_missing", "Mimic does not expose analyze_reference exactly once.");
            if (!string.Equals(tool.InputSchemaSha256, ExpectedSchemaSha256, StringComparison.Ordinal))
                return Failed("analysis.mimic_schema_drift", "Mimic analyze_reference input schema does not match the pinned schema.");

            toolCallStarted = true;
            MimicMcpCallResult call = await session.CallToolAsync(
                ToolName,
                new Dictionary<string, object?> { ["video"] = request.FilePath },
                linked.Token);
            if (IsWorkspaceOverBudget())
                return Failed(
                    "analysis.mimic_workspace_budget_exceeded",
                    $"Mimic workspace exceeds the configured {options.MaxWorkspaceBytes} byte limit.");
            long outputBytes = call.TextContent.Sum(static text => (long)Encoding.UTF8.GetByteCount(text));
            if (outputBytes > options.MaxOutputBytes)
                return Failed("analysis.mimic_output_limit", "Mimic text output exceeded the configured byte limit.");
            if (call.IsError)
                return Failed(
                    "analysis.mimic_tool_error",
                    call.TextContent.Count == 1 ? call.TextContent[0] : "Mimic returned an unspecified tool error.");
            if (call.TextContent.Count != 1)
                return Failed("analysis.mimic_content_invalid", "Mimic must return exactly one text result.");

            referenceStream.Position = 0;
            string hashAfterAnalysis = Convert.ToHexStringLower(
                await SHA256.HashDataAsync(referenceStream, linked.Token));
            if (!string.Equals(referenceSha256, hashAfterAnalysis, StringComparison.Ordinal))
                return Failed("analysis.mimic_reference_hash_mismatch", "Reference bytes changed during Mimic analysis.");

            return ParseResult(call.TextContent[0], referenceSha256, probedMetadata);
        }
        catch (OperationCanceledException) when (budgetExceeded.IsCancellationRequested)
        {
            const string code = "analysis.mimic_workspace_budget_exceeded";
            string message = $"Mimic workspace exceeded the configured {options.MaxWorkspaceBytes} byte limit; session was stopped.";
            return toolCallStarted
                ? new ReferenceStyleStructureResult.UnknownResult(code, message)
                : Failed(code, message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return toolCallStarted
                ? new ReferenceStyleStructureResult.UnknownResult(
                    "analysis.mimic_unknown_result",
                    "Mimic may have completed after host cancellation and will not be repeated automatically.")
                : new ReferenceStyleStructureResult.Cancelled("analysis.cancelled", "Mimic analysis was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return toolCallStarted
                ? new ReferenceStyleStructureResult.UnknownResult(
                    "analysis.mimic_unknown_result",
                    $"Mimic may have completed after the {options.Deadline.TotalMilliseconds:0} ms deadline and will not be repeated automatically.")
                : new ReferenceStyleStructureResult.Cancelled(
                    "analysis.mimic_timeout",
                    $"Mimic deadline exceeded after {options.Deadline.TotalMilliseconds:0} ms.");
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or McpException
            or ClientTransportClosedException)
        {
            return toolCallStarted
                ? new ReferenceStyleStructureResult.UnknownResult(
                    "analysis.mimic_unknown_result",
                    $"Mimic transport closed after the tool call started: {exception.Message}")
                : Failed("analysis.mimic_failed", exception.Message);
        }
        finally
        {
            monitorStop.Cancel();
            if (monitor is not null) await monitor;
            if (workingDirectory is not null)
            {
                while (true)
                {
                    try
                    {
                        Directory.Delete(workingDirectory, recursive: true);
                        break;
                    }
                    catch (DirectoryNotFoundException) { break; }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // Kill дерева процессов возвращается раньше освобождения файловых дескрипторов.
                        // Не выходим за общий deadline; оставшийся mimic-* подберёт stale cleanup.
                        TimeSpan remaining = options.Deadline - Stopwatch.GetElapsedTime(startedAt);
                        if (remaining <= TimeSpan.Zero) break;
                        await Task.Delay(remaining < TimeSpan.FromMilliseconds(20) ? remaining : TimeSpan.FromMilliseconds(20));
                    }
                }
            }
            if (entered) sessionSlots.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => sessionSlots.Dispose();

    private ReferenceStyleStructureResult ParseResult(string text, string referenceSha256, MediaMetadata? probedMetadata)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("styleSpec", out JsonElement styleSpec)
                || styleSpec.ValueKind != JsonValueKind.Object)
                return InvalidOutput("Mimic result does not contain an object styleSpec.");
            if (!HasExactlyProperties(styleSpec,
                    "source", "durationSeconds", "width", "height", "fps", "shots",
                    "transitions", "overlayChanges", "captions", "beats", "bpm"))
                return InvalidOutput("Mimic styleSpec contains missing, duplicate, or unsupported fields.");

            if (styleSpec.GetProperty("source").ValueKind != JsonValueKind.String)
                return InvalidOutput("Mimic styleSpec source must be a string.");
            decimal durationSeconds = ReadPositiveDecimal(styleSpec, "durationSeconds");
            if (durationSeconds > (decimal)options.MaxReferenceDuration.TotalSeconds)
                return Failed("analysis.mimic_duration_limit", "Mimic reference duration exceeded the configured limit.");
            int width = ReadPositiveInt32(styleSpec, "width", 16_384);
            int height = ReadPositiveInt32(styleSpec, "height", 16_384);
            decimal fps = ReadPositiveDecimal(styleSpec, "fps");
            if (fps > 1_000m) throw new JsonException("Mimic styleSpec fps exceeds the supported range.");

            ValidateTransitions(styleSpec, durationSeconds);
            ValidateOverlayChanges(styleSpec, durationSeconds);
            ValidateArray(styleSpec, "beats", JsonValueKind.Number);
            if (styleSpec.GetProperty("captions").ValueKind != JsonValueKind.Null)
                return InvalidOutput("Mimic captions must be unavailable on Windows.");

            JsonElement shotsElement = styleSpec.GetProperty("shots");
            if (shotsElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Mimic styleSpec shots must be an array.");
            JsonElement[] rawShots = shotsElement.EnumerateArray().ToArray();
            if (rawShots.Length is < 1 or > 1_000)
                throw new JsonException("Mimic styleSpec must contain between one and 1000 shots.");

            var measuredShots = new List<(decimal Start, decimal End, ReferenceMotionCategory Motion)>(rawShots.Length);
            decimal expectedStart = 0m;
            foreach (JsonElement shot in rawShots)
            {
                if (shot.ValueKind != JsonValueKind.Object || !HasExactlyProperties(shot, "start", "end", "motion"))
                    throw new JsonException("Mimic shot contains missing, duplicate, or unsupported fields.");
                decimal start = ReadNonNegativeDecimal(shot, "start");
                decimal end = ReadPositiveDecimal(shot, "end");
                if (start != expectedStart || end <= start)
                    throw new JsonException("Mimic shots must be positive and contiguous.");
                measuredShots.Add((start, end, ReadMotion(shot.GetProperty("motion"))));
                expectedStart = end;
            }
            decimal shotTimelineSeconds = measuredShots[^1].End;
            if (shotTimelineSeconds <= 0m)
                throw new JsonException("Mimic shot timeline must be positive.");
            // Mimic округляет границы shots до сотых секунды и использует VIDEO duration,
            // а durationSeconds берёт из контейнера. Допускаем только малый хвост при
            // подтверждённых аудиопотоке и длительности контейнера; сами shots не растягиваем.
            decimal durationDifference = durationSeconds - shotTimelineSeconds;
            bool roundedEndpoint = Math.Abs(durationDifference) <= 0.005m;
            bool verifiedAudioPadding = durationDifference is > 0m and <= 0.100m
                && probedMetadata is not null && !probedMetadata.AudioStreams.IsEmpty
                && Math.Abs(probedMetadata.DurationMicroseconds / 1_000_000m - durationSeconds) <= 0.005m;
            if (!roundedEndpoint && !verifiedAudioPadding)
                throw new JsonException("Mimic shot timeline must match the measured duration.");

            ImmutableArray<ReferenceStyleShot> shots = measuredShots
                .Select(shot => new ReferenceStyleShot(
                    shot.Start / shotTimelineSeconds,
                    shot.End / shotTimelineSeconds,
                    shot.Motion))
                .ToImmutableArray();
            JsonElement bpmElement = styleSpec.GetProperty("bpm");
            StyleMetric bpm = bpmElement.ValueKind switch
            {
                JsonValueKind.Null => StyleMetric.Unknown(),
                JsonValueKind.Number when bpmElement.TryGetDecimal(out decimal value) && value > 0m =>
                    StyleMetric.Known(value, 1m),
                _ => throw new JsonException("Mimic styleSpec bpm must be null or a positive number.")
            };
            var analysis = new ReferenceStyleAnalysis(
                new ReferenceMediaMetadata(
                    checked((long)decimal.Round(durationSeconds * 1_000m, 0, MidpointRounding.AwayFromZero)),
                    width,
                    height,
                    ToFrameRate(fps)),
                shots,
                bpm,
                new ReferenceCaptionAvailability(
                    ReferenceCaptionAvailabilityStatus.Unavailable,
                    ReferenceCaptionUnavailableReason.WindowsOcrUnavailable));
            return new ReferenceStyleStructureResult.Succeeded(
                analysis,
                new ReferenceStyleStructureProvenance(
                    ExpectedServerVersion,
                    ExpectedCommitSha,
                    ExpectedSchemaSha256,
                    referenceSha256));
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or OverflowException)
        {
            return InvalidOutput(exception.Message);
        }
    }

    private static ReferenceMotionCategory ReadMotion(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null) return ReferenceMotionCategory.Unknown;
        if (element.ValueKind != JsonValueKind.Object
            || !HasExactlyProperties(element, "type", "scaleTo", "panX", "panY", "easing"))
            throw new JsonException("Mimic shot motion has an invalid shape.");
        string? type = element.GetProperty("type").GetString();
        if (element.GetProperty("scaleTo").ValueKind != JsonValueKind.Number
            || element.GetProperty("panX").ValueKind != JsonValueKind.Number
            || element.GetProperty("panY").ValueKind != JsonValueKind.Number
            || element.GetProperty("easing").ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new JsonException("Mimic shot motion contains invalid measurements.");
        return type switch
        {
            "static" => ReferenceMotionCategory.Static,
            "pan" => ReferenceMotionCategory.Pan,
            "zoom" => ReferenceMotionCategory.Zoom,
            "zoom+pan" => ReferenceMotionCategory.ZoomPan,
            _ => throw new JsonException("Mimic shot motion type is unsupported.")
        };
    }

    private static FrameRate ToFrameRate(decimal value)
    {
        value = decimal.Round(value, 6, MidpointRounding.AwayFromZero);
        int scale = (decimal.GetBits(value)[3] >> 16) & 0x7F;
        int denominator = 1;
        for (int index = 0; index < scale; index++) denominator *= 10;
        int numerator = checked((int)(value * denominator));
        return new FrameRate(numerator, denominator);
    }

    private static decimal ReadPositiveDecimal(JsonElement parent, string propertyName)
    {
        decimal value = ReadNonNegativeDecimal(parent, propertyName);
        return value > 0m ? value : throw new JsonException($"Mimic {propertyName} must be positive.");
    }

    private static decimal ReadNonNegativeDecimal(JsonElement parent, string propertyName)
    {
        JsonElement element = parent.GetProperty(propertyName);
        return element.ValueKind == JsonValueKind.Number
            && element.TryGetDecimal(out decimal value)
            && value >= 0m
            ? value
            : throw new JsonException($"Mimic {propertyName} must be a non-negative number.");
    }

    private static int ReadPositiveInt32(JsonElement parent, string propertyName, int maximum)
    {
        JsonElement element = parent.GetProperty(propertyName);
        return element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out int value)
            && value is > 0
            && value <= maximum
            ? value
            : throw new JsonException($"Mimic {propertyName} must be a supported positive integer.");
    }

    private static void ValidateArray(JsonElement parent, string propertyName, JsonValueKind itemKind)
    {
        JsonElement element = parent.GetProperty(propertyName);
        if (element.ValueKind != JsonValueKind.Array
            || element.EnumerateArray().Any(item => item.ValueKind != itemKind))
            throw new JsonException($"Mimic {propertyName} has an invalid shape.");
    }

    private static void ValidateOverlayChanges(JsonElement parent, decimal durationSeconds)
    {
        JsonElement changes = parent.GetProperty("overlayChanges");
        if (changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() > 1_000)
            throw new JsonException("Mimic overlayChanges must be an array of at most 1000 timestamps.");
        foreach (JsonElement change in changes.EnumerateArray())
        {
            if (change.ValueKind != JsonValueKind.Number || !change.TryGetDecimal(out decimal time)
                || time < 0m || time > durationSeconds)
                throw new JsonException("Mimic overlayChanges contains an invalid timestamp.");
        }
        // Времена смены наложений не являются разрешёнными монтажными операциями профиля V3.
    }

    private static void ValidateTransitions(JsonElement parent, decimal durationSeconds)
    {
        JsonElement transitions = parent.GetProperty("transitions");
        if (transitions.ValueKind != JsonValueKind.Array || transitions.GetArrayLength() > 1_000)
            throw new JsonException("Mimic transitions must be an array of at most 1000 measurements.");
        foreach (JsonElement transition in transitions.EnumerateArray())
        {
            if (transition.ValueKind != JsonValueKind.Object
                || !(HasExactlyProperties(transition, "time", "kind", "durationSeconds")
                    || HasExactlyProperties(transition, "time", "kind", "durationSeconds", "direction")))
                throw new JsonException("Mimic transition has an invalid shape.");
            decimal time = ReadNonNegativeDecimal(transition, "time");
            decimal length = ReadPositiveDecimal(transition, "durationSeconds");
            if (time > durationSeconds || length > durationSeconds)
                throw new JsonException("Mimic transition measurements exceed the reference duration.");
            JsonElement kind = transition.GetProperty("kind");
            if (kind.ValueKind != JsonValueKind.String
                || kind.GetString() is not ("cut" or "dissolve" or "dip-to-black" or "dip-to-white" or "wipe"))
                throw new JsonException("Mimic transition kind is unsupported.");
            if (transition.TryGetProperty("direction", out JsonElement direction)
                && (kind.GetString() != "wipe" || direction.ValueKind != JsonValueKind.String
                    || direction.GetString() is not ("left" or "right" or "up" or "down")))
                throw new JsonException("Mimic transition direction is invalid.");
            // Проверяем ответ закреплённого провайдера, но не переносим непроверенные эффекты в профиль V3.
        }
    }

    private static bool HasExactlyProperties(JsonElement element, params string[] expected)
    {
        JsonProperty[] properties = element.EnumerateObject().ToArray();
        return properties.Length == expected.Length
            && properties.Select(static property => property.Name).Distinct(StringComparer.Ordinal).Count() == expected.Length
            && expected.All(name => properties.Any(property => string.Equals(property.Name, name, StringComparison.Ordinal)));
    }

    private static ReferenceStyleStructureResult InvalidOutput(string message) =>
        Failed("analysis.mimic_output_invalid", message);

    private string CreateWorkingDirectory()
    {
        string directory = Path.Combine(options.WorkspaceRoot, $"mimic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private void CleanupStaleWorkingDirectories()
    {
        DateTime threshold = DateTime.UtcNow - options.StaleWorkingDirectoryAge;
        foreach (string directory in Directory.EnumerateDirectories(
                     options.WorkspaceRoot, "mimic-*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0
                    && Directory.GetLastWriteTimeUtc(directory) <= threshold)
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private bool IsWorkspaceOverBudget()
    {
        long total = 0;
        EnumerationOptions enumeration = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (string file in Directory.EnumerateFiles(options.WorkspaceRoot, "*", enumeration))
        {
            total = checked(total + new FileInfo(file).Length);
            if (total > options.MaxWorkspaceBytes) return true;
        }
        return false;
    }

    private async Task MonitorWorkspaceAsync(CancellationTokenSource exceeded, CancellationToken cancellationToken)
    {
        try
        {
            using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(100));
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                if (!IsWorkspaceOverBudget()) continue;
                exceeded.Cancel();
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OverflowException)
        {
            // Если размер каталога нельзя проверить, продолжать внешний процесс небезопасно.
            exceeded.Cancel();
        }
    }

    private bool TryValidatePaths(string videoPath, out string errorCode, out string error)
    {
        if (!IsSafeExistingLocalPath(options.NodeExecutablePath, expectDirectory: false)
            || !string.Equals(Path.GetFileName(options.NodeExecutablePath),
                OperatingSystem.IsWindows() ? "node.exe" : "node",
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            errorCode = "analysis.mimic_path_invalid";
            error = "Node executable must be an existing absolute local native Node path without traversal or reparse points.";
            return false;
        }
        if (!IsSafeExistingLocalPath(options.ServerEntryPath, expectDirectory: false)
            || !string.Equals(Path.GetFileName(options.ServerEntryPath), "index.js", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(Path.GetDirectoryName(options.ServerEntryPath)), "dist", StringComparison.OrdinalIgnoreCase))
        {
            errorCode = "analysis.mimic_path_invalid";
            error = "Mimic entry must be an existing absolute local dist/index.js path without traversal or reparse points.";
            return false;
        }
        if (!IsSafeExistingLocalPath(options.WorkspaceRoot, expectDirectory: true))
        {
            errorCode = "analysis.mimic_path_invalid";
            error = "Mimic workspace must be an existing absolute local directory without traversal or reparse points.";
            return false;
        }
        if (!IsSafeExistingLocalPath(videoPath, expectDirectory: false))
        {
            errorCode = "analysis.mimic_path_invalid";
            error = "Reference video must be an existing absolute local path without traversal or reparse points.";
            return false;
        }
        if (verifyPackageIntegrity && !HasExpectedPackageTreeHash(options.ServerEntryPath))
        {
            errorCode = "analysis.mimic_package_integrity_mismatch";
            error = "Installed Mimic package bytes do not match pinned mimic-reels-mcp 0.4.0.";
            return false;
        }
        errorCode = string.Empty;
        error = string.Empty;
        return true;
    }

    private static bool HasExpectedPackageTreeHash(string serverEntryPath)
    {
        try
        {
            string? packageRoot = Directory.GetParent(Path.GetDirectoryName(serverEntryPath)!)?.FullName;
            if (packageRoot is null) return false;
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string file in Directory.EnumerateFiles(packageRoot, "*", SearchOption.AllDirectories)
                         .Where(path => !Path.GetRelativePath(packageRoot, path).Split(
                             [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                             StringSplitOptions.RemoveEmptyEntries).Contains("node_modules", StringComparer.OrdinalIgnoreCase))
                         .OrderBy(path => Path.GetRelativePath(packageRoot, path).Replace('\\', '/'), StringComparer.Ordinal))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return false;
                string relativePath = Path.GetRelativePath(packageRoot, file).Replace('\\', '/');
                hash.AppendData(Encoding.UTF8.GetBytes(relativePath));
                hash.AppendData([0]);
                hash.AppendData(File.ReadAllBytes(file));
                hash.AppendData([0]);
            }
            return string.Equals(
                Convert.ToHexStringLower(hash.GetHashAndReset()),
                ExpectedPackageTreeSha256,
                StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsSafeExistingLocalPath(string? path, bool expectDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)
                || path.StartsWith("\\\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal)
                || !Path.IsPathFullyQualified(path)
                || Uri.TryCreate(path, UriKind.Absolute, out Uri? uri) && !uri.IsFile)
                return false;

            string root = Path.GetPathRoot(path) ?? string.Empty;
            string relative = path[root.Length..];
            if (relative.Split(
                    [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                    StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment is "." or ".." || segment.Contains(':')))
                return false;
            string fullPath = Path.GetFullPath(path);
            if (expectDirectory ? !Directory.Exists(fullPath) : !File.Exists(fullPath))
                return false;

            string current = root;
            foreach (string segment in Path.GetRelativePath(root, fullPath).Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static ReferenceStyleStructureResult Failed(string code, string message) =>
        new ReferenceStyleStructureResult.Failed(code, message);

    private static bool IsSha256(string value) =>
        value.Length == 64
        && value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    internal static bool IsPinnedProvenance(ReferenceStyleStructureProvenance provenance) =>
        string.Equals(provenance.AnalyzerVersion, ExpectedServerVersion, StringComparison.Ordinal)
        && string.Equals(provenance.CommitSha, ExpectedCommitSha, StringComparison.Ordinal)
        && string.Equals(provenance.ToolSchemaSha256, ExpectedSchemaSha256, StringComparison.Ordinal);
}
