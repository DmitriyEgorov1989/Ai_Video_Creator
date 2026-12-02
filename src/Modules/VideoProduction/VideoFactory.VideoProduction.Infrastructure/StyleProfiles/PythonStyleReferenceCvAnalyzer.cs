using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Запускает изолированный Python CV-worker над временными уменьшенными кадрами.</summary>
public sealed class PythonStyleReferenceCvAnalyzer : IStyleReferenceCvAnalyzer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly IProcessRunner processRunner;
    private readonly string ffmpegPath;
    private readonly string pythonPath;
    private readonly string workerPath;
    private readonly TimeSpan timeout;
    private readonly int maxOutputBytes;

    /// <summary>Создаёт Python CV-адаптер.</summary>
    public PythonStyleReferenceCvAnalyzer(
        IProcessRunner processRunner,
        string ffmpegPath,
        string pythonPath,
        string workerPath,
        TimeSpan timeout,
        int maxOutputBytes)
    {
        this.processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(pythonPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(workerPath);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (maxOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        this.ffmpegPath = ffmpegPath;
        this.pythonPath = pythonPath;
        this.workerPath = workerPath;
        this.timeout = timeout;
        this.maxOutputBytes = maxOutputBytes;
    }

    /// <inheritdoc />
    public async Task<StyleReferenceCvResult> AnalyzeAsync(
        StyleReferenceCvRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.HardCutCount < 0 || request.FrameTimestampsMicroseconds is null
            || request.FrameTimestampsMicroseconds.Count is < 1 or > 5
            || request.FrameTimestampsMicroseconds.Any(timestamp => timestamp < 0))
            return Failed("analysis.style_cv_invalid_request", "CV analysis requires one to five valid frame timestamps.");

        string temporaryDirectory = Path.Combine(Path.GetTempPath(), $"style-cv-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(temporaryDirectory);
            List<string> framePaths = [];
            for (int index = 0; index < request.FrameTimestampsMicroseconds.Count; index++)
            {
                string framePath = Path.Combine(temporaryDirectory, $"{index:D3}.ppm");
                ProcessExecutionResult extraction = await processRunner.RunAsync(
                    new ProcessStartRequest(
                        ffmpegPath,
                        [
                            "-v", "error", "-nostdin", "-y",
                            "-ss", (request.FrameTimestampsMicroseconds[index] / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture),
                            "-i", request.FilePath,
                            "-frames:v", "1", "-vf", "scale=160:-2", "-pix_fmt", "rgb24",
                            "-c:v", "ppm", "-f", "image2", framePath
                        ],
                        timeout,
                        maxOutputBytes),
                    cancellationToken);
                if (!extraction.IsSuccess)
                    return ProcessFailure(extraction, "analysis.style_cv_frame_failed");
                framePaths.Add(framePath);
            }

            List<string> arguments = [workerPath];
            foreach (string framePath in framePaths)
            {
                arguments.Add("--frame");
                arguments.Add(framePath);
            }
            arguments.Add("--hard-cut-count");
            arguments.Add(request.HardCutCount.ToString(CultureInfo.InvariantCulture));
            ProcessExecutionResult process = await processRunner.RunAsync(
                new ProcessStartRequest(pythonPath, arguments, timeout, maxOutputBytes),
                cancellationToken);
            if (!process.IsSuccess)
                return ProcessFailure(process, "analysis.style_cv_failed");
            if (process.StandardOutputTruncated || process.StandardErrorTruncated)
                return Failed("analysis.style_cv_output_truncated", "CV worker output exceeded the configured limit.");

            try
            {
                CvDocument? document = JsonSerializer.Deserialize<CvDocument>(process.StandardOutput, JsonOptions);
                if (document is null || document.SchemaVersion != 1 || !IsSafeVersion(document.AnalyzerVersion))
                    return Failed("analysis.style_cv_schema_invalid", "CV worker returned an unsupported schema version.");
                return new StyleReferenceCvResult.Succeeded(new StyleReferenceCvAnalysis(
                    ReadCategory<ExposureStyle>(document.Exposure),
                    ReadCategory<PaletteStyle>(document.Palette),
                    ReadCategory<CaptionLayout>(document.Captions),
                    ReadCategory<TransitionKind>(document.Transitions),
                    document.AnalyzerVersion!));
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                return Failed("analysis.style_cv_output_invalid", exception.Message);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new StyleReferenceCvResult.Cancelled("analysis.cancelled", "CV analysis was cancelled.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failed("analysis.style_cv_workspace_failed", exception.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(temporaryDirectory))
                    Directory.Delete(temporaryDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsSafeVersion(string? value) =>
        value is { Length: > 0 and <= 128 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '+' or '-');

    private static StyleCategory<T> ReadCategory<T>(CvCategory? category) where T : struct, Enum
    {
        if (category is null || !Enum.TryParse(category.Value, ignoreCase: false, out T value) || !Enum.IsDefined(value))
            throw new JsonException($"CV worker returned an invalid {typeof(T).Name} category.");
        return new StyleCategory<T>(value, category.ConfidenceFraction);
    }

    private static StyleReferenceCvResult ProcessFailure(ProcessExecutionResult result, string fallbackCode) =>
        result.Status == ProcessExecutionStatus.Cancelled
            ? new StyleReferenceCvResult.Cancelled(
                result.ErrorCode ?? "analysis.cancelled",
                result.ErrorMessage ?? "CV analysis was cancelled.")
            : Failed(
                ReadWorkerErrorCode(result.StandardError) ?? result.ErrorCode ?? fallbackCode,
                string.IsNullOrWhiteSpace(result.StandardError)
                    ? result.ErrorMessage ?? "CV analysis failed."
                    : result.StandardError.Trim());

    private static string? ReadWorkerErrorCode(string standardError)
    {
        int separator = standardError.IndexOf(':');
        string code = separator > 0 ? standardError[..separator].Trim() : string.Empty;
        return code.StartsWith("style_cv.", StringComparison.Ordinal)
            && code.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_')
            ? code
            : null;
    }

    private static StyleReferenceCvResult Failed(string code, string message) =>
        new StyleReferenceCvResult.Failed(code, message);

    private sealed record CvDocument(
        int SchemaVersion,
        string? AnalyzerVersion,
        CvCategory? Palette,
        CvCategory? Exposure,
        CvCategory? Captions,
        CvCategory? Transitions);

    private sealed record CvCategory(string Value, decimal ConfidenceFraction);
}
