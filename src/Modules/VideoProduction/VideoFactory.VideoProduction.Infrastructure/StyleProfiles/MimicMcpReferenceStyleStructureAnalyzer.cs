using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Проверяет и вызывает единственный разрешённый инструмент закреплённого Mimic MCP server.</summary>
public sealed class MimicMcpReferenceStyleStructureAnalyzer : IReferenceStyleStructureAnalyzer, IDisposable
{
    private const string ToolName = "analyze_reference";
    private const string ExpectedServerVersion = "0.4.0";
    private const string ExpectedSchemaSha256 = "cba68e7557b43bff16485a1a14f326328decabaa811f55b3d6dd025e6d3eb265";
    private readonly MimicMcpAdapterOptions options;
    private readonly IMimicMcpSessionFactory sessionFactory;
    private readonly SemaphoreSlim sessionSlots;

    /// <summary>Создаёт ограниченный Mimic MCP adapter с production session factory.</summary>
    /// <param name="options">Доверенная конфигурация запуска; <see langword="null" /> недопустима.</param>
    public MimicMcpReferenceStyleStructureAnalyzer(MimicMcpAdapterOptions options)
        : this(options, new SdkMimicMcpSessionFactory(options))
    {
    }

    internal MimicMcpReferenceStyleStructureAnalyzer(
        MimicMcpAdapterOptions options,
        IMimicMcpSessionFactory sessionFactory)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        this.sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        if (options.Deadline <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.ShutdownTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.ShutdownTimeout >= options.Deadline) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxConcurrentSessions <= 0) throw new ArgumentOutOfRangeException(nameof(options));
        if (options.MaxReferenceDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        sessionSlots = new SemaphoreSlim(options.MaxConcurrentSessions, options.MaxConcurrentSessions);
    }

    /// <inheritdoc />
    public async Task<ReferenceStyleStructureResult> AnalyzeAsync(
        ReferenceStyleStructureRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!TryValidatePaths(request.FilePath, out string pathError))
            return Failed("analysis.mimic_path_invalid", pathError);
        using var deadline = new CancellationTokenSource(options.Deadline - options.ShutdownTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        bool entered = false;
        string? workingDirectory = null;
        try
        {
            await sessionSlots.WaitAsync(linked.Token);
            entered = true;
            workingDirectory = CreateWorkingDirectory();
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

            MimicMcpCallResult call = await session.CallToolAsync(
                ToolName,
                new Dictionary<string, object?> { ["video"] = request.FilePath },
                linked.Token);
            long outputBytes = call.TextContent.Sum(static text => (long)Encoding.UTF8.GetByteCount(text));
            if (outputBytes > options.MaxOutputBytes)
                return Failed("analysis.mimic_output_limit", "Mimic text output exceeded the configured byte limit.");
            if (call.IsError)
                return Failed(
                    "analysis.mimic_tool_error",
                    call.TextContent.Count == 1 ? call.TextContent[0] : "Mimic returned an unspecified tool error.");
            if (call.TextContent.Count != 1)
                return Failed("analysis.mimic_content_invalid", "Mimic must return exactly one text result.");

            return ParseResult(call.TextContent[0]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ReferenceStyleStructureResult.Cancelled("analysis.cancelled", "Mimic analysis was cancelled.");
        }
        catch (OperationCanceledException)
        {
            return new ReferenceStyleStructureResult.Cancelled(
                "analysis.mimic_timeout",
                $"Mimic deadline exceeded after {options.Deadline.TotalMilliseconds:0} ms.");
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or McpException
            or ClientTransportClosedException)
        {
            return Failed("analysis.mimic_failed", exception.Message);
        }
        finally
        {
            if (workingDirectory is not null)
            {
                try
                {
                    Directory.Delete(workingDirectory, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
            if (entered) sessionSlots.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => sessionSlots.Dispose();

    private ReferenceStyleStructureResult ParseResult(string text)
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

            ValidateArray(styleSpec, "transitions", JsonValueKind.Object);
            ValidateArray(styleSpec, "overlayChanges", JsonValueKind.Number);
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
            return new ReferenceStyleStructureResult.Succeeded(analysis);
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

    private bool TryValidatePaths(string videoPath, out string error)
    {
        if (!IsSafeExistingLocalPath(options.NodeExecutablePath, expectDirectory: false)
            || !string.Equals(Path.GetFileName(options.NodeExecutablePath), "node.exe", StringComparison.OrdinalIgnoreCase))
        {
            error = "Node executable must be an existing absolute local node.exe path without traversal or reparse points.";
            return false;
        }
        if (!IsSafeExistingLocalPath(options.ServerEntryPath, expectDirectory: false)
            || !string.Equals(Path.GetFileName(options.ServerEntryPath), "index.js", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(Path.GetDirectoryName(options.ServerEntryPath)), "dist", StringComparison.OrdinalIgnoreCase))
        {
            error = "Mimic entry must be an existing absolute local dist/index.js path without traversal or reparse points.";
            return false;
        }
        if (!IsSafeExistingLocalPath(options.WorkspaceRoot, expectDirectory: true))
        {
            error = "Mimic workspace must be an existing absolute local directory without traversal or reparse points.";
            return false;
        }
        if (!IsSafeExistingLocalPath(videoPath, expectDirectory: false))
        {
            error = "Reference video must be an existing absolute local path without traversal or reparse points.";
            return false;
        }
        error = string.Empty;
        return true;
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
}
