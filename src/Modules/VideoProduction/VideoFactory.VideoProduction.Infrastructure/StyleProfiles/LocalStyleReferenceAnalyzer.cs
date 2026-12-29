using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using VideoFactory.VideoProduction.Application.Analysis;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Application.Processes;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Строит детерминированные локальные признаки монтажного стиля.</summary>
public sealed class LocalStyleReferenceAnalyzer : IStyleReferenceAnalyzer
{
    private const decimal MeasurementConfidence = 1m;
    private static readonly Regex MotionMetric = new(
        @"lavfi\.signalstats\.YDIF=(?<value>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private readonly IMediaProbe mediaProbe;
    private readonly ISceneBoundaryDetector sceneBoundaryDetector;
    private readonly IProcessRunner processRunner;
    private readonly string ffmpegPath;
    private readonly string ffprobePath;
    private readonly TimeSpan processTimeout;
    private readonly int maxOutputBytes;
    private readonly IAudioActivityDetector? audioActivityDetector;
    private readonly IWhisperTranscriber? whisperTranscriber;
    private readonly IOutputAudioQualityAnalyzer? audioQualityAnalyzer;
    private readonly IStyleReferenceCvAnalyzer? cvAnalyzer;

    /// <summary>Создаёт локальный анализатор эталонного ролика.</summary>
    /// <param name="mediaProbe">Адаптер чтения metadata; <see langword="null" /> недопустим.</param>
    /// <param name="sceneBoundaryDetector">Адаптер определения сцен; <see langword="null" /> недопустим.</param>
    /// <param name="processRunner">Безопасный запускатель FFmpeg; <see langword="null" /> недопустим.</param>
    /// <param name="ffmpegPath">Путь или имя FFmpeg; <see langword="null" /> недопустим.</param>
    /// <param name="processTimeout">Максимальная длительность одного запуска FFmpeg.</param>
    /// <param name="maxOutputBytes">Максимальный объём вывода одного процесса в байтах.</param>
    /// <param name="audioActivityDetector">Адаптер речевой активности или <see langword="null" />, если признак недоступен.</param>
    /// <param name="whisperTranscriber">Локальный Whisper adapter или <see langword="null" />, если распознавание недоступно.</param>
    /// <param name="audioQualityAnalyzer">Адаптер LUFS/dBTP или <see langword="null" />, если измерение недоступно.</param>
    /// <param name="cvAnalyzer">Локальный CV-адаптер или <see langword="null" />, если признаки недоступны.</param>
    /// <param name="ffprobePath">Путь или имя FFprobe для фиксации фактической версии в provenance.</param>
    public LocalStyleReferenceAnalyzer(
        IMediaProbe mediaProbe,
        ISceneBoundaryDetector sceneBoundaryDetector,
        IProcessRunner processRunner,
        string ffmpegPath,
        TimeSpan processTimeout,
        int maxOutputBytes,
        IAudioActivityDetector? audioActivityDetector = null,
        IWhisperTranscriber? whisperTranscriber = null,
        IOutputAudioQualityAnalyzer? audioQualityAnalyzer = null,
        IStyleReferenceCvAnalyzer? cvAnalyzer = null,
        string ffprobePath = "ffprobe")
    {
        this.mediaProbe = mediaProbe ?? throw new ArgumentNullException(nameof(mediaProbe));
        this.sceneBoundaryDetector = sceneBoundaryDetector ?? throw new ArgumentNullException(nameof(sceneBoundaryDetector));
        this.processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(ffprobePath);
        if (processTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(processTimeout));
        if (maxOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxOutputBytes));
        this.ffmpegPath = ffmpegPath;
        this.ffprobePath = ffprobePath;
        this.processTimeout = processTimeout;
        this.maxOutputBytes = maxOutputBytes;
        this.audioActivityDetector = audioActivityDetector;
        this.whisperTranscriber = whisperTranscriber;
        this.audioQualityAnalyzer = audioQualityAnalyzer;
        this.cvAnalyzer = cvAnalyzer;
    }

    /// <inheritdoc />
    public async Task<StyleReferenceAnalysisResult> AnalyzeAsync(
        StyleReferenceAnalysisRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await AnalyzeCoreAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Cancelled();
        }
    }

    private async Task<StyleReferenceAnalysisResult> AnalyzeCoreAsync(
        StyleReferenceAnalysisRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
            return new StyleReferenceAnalysisResult.Cancelled("analysis.cancelled", "Style reference analysis was cancelled.");
        if (string.IsNullOrWhiteSpace(request.FilePath)
            || request.ReferenceSha256.Length != 64
            || request.ReferenceSha256.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            return Failed("analysis.style_reference_invalid_request", "A file path and lowercase SHA-256 are required.");
        if ((request.FrameOutputRoot is null) != (request.FrameRelativeDirectory is null)
            || request.FrameOutputRoot is not null
            && !TryResolveOutputDirectory(request.FrameOutputRoot, request.FrameRelativeDirectory!, out _))
            return Failed("analysis.frame_path_invalid", "Frame output directory must remain inside the trusted root.");

        (string? ffmpegVersion, StyleReferenceAnalysisResult? ffmpegVersionFailure) =
            await ReadToolVersionAsync(ffmpegPath, "ffmpeg", cancellationToken);
        if (ffmpegVersionFailure is not null) return ffmpegVersionFailure;
        (string? ffprobeVersion, StyleReferenceAnalysisResult? ffprobeVersionFailure) =
            await ReadToolVersionAsync(ffprobePath, "ffprobe", cancellationToken);
        if (ffprobeVersionFailure is not null) return ffprobeVersionFailure;

        MediaProbeResult probe = await mediaProbe.ProbeAsync(
            new ProbeRequest(request.FilePath, processTimeout, maxOutputBytes),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested || probe.ErrorCode == "process.cancelled")
            return Cancelled();
        if (!probe.IsSuccess)
            return Failed(probe.ErrorCode, probe.ErrorMessage);

        long durationMicroseconds = probe.Metadata!.DurationMicroseconds;
        SceneDetectionResult detection = await sceneBoundaryDetector.DetectAsync(
            new SceneDetectionRequest(request.FilePath, durationMicroseconds),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested || detection.ErrorCode == "process.cancelled")
            return Cancelled();
        if (!detection.IsSuccess)
            return Failed(detection.ErrorCode, detection.ErrorMessage);

        decimal[] durationsMilliseconds = detection.Scenes
            .Select(scene => scene.DurationMicroseconds / 1_000m)
            .OrderBy(static duration => duration)
            .ToArray();
        if (durationsMilliseconds.Length == 0)
            return Failed("analysis.scenes_missing", "Scene detection returned no scenes.");

        var pacing = new PacingStyleProfile(
            StyleMetric.Known(durationMicroseconds / 1_000m, MeasurementConfidence),
            StyleMetric.Known(durationsMilliseconds.Length, MeasurementConfidence),
            StyleMetric.Known(
                Math.Round((durationsMilliseconds.Length - 1) * 60_000m / (durationMicroseconds / 1_000m), 3),
                MeasurementConfidence),
            StyleMetric.Known(Percentile(durationsMilliseconds, 0.5m), MeasurementConfidence),
            StyleMetric.Known(Percentile(durationsMilliseconds, 0.25m), MeasurementConfidence),
            StyleMetric.Known(Percentile(durationsMilliseconds, 0.75m), MeasurementConfidence),
            StyleMetric.Known(detection.Scenes[0].DurationMicroseconds / 1_000m, MeasurementConfidence));

        StyleMetric unknownMetric = StyleMetric.Unknown();
        bool hasAudio = probe.Metadata.AudioStreams.Length > 0;
        SpeechStyleProfile speech;
        AudioStyleProfile audio;
        if (request.VisualFramesOnly)
        {
            speech = new SpeechStyleProfile(unknownMetric, unknownMetric, unknownMetric);
            audio = new AudioStyleProfile(unknownMetric, unknownMetric);
        }
        else if (!hasAudio)
        {
            speech = new SpeechStyleProfile(
                StyleMetric.Known(0m, MeasurementConfidence),
                unknownMetric,
                StyleMetric.Known(0m, MeasurementConfidence));
            audio = new AudioStyleProfile(unknownMetric, unknownMetric);
        }
        else
        {
            (audio, bool confirmedSilent, StyleReferenceAnalysisResult? audioFailure) = await AnalyzeAudioAsync(
                request.FilePath,
                cancellationToken);
            if (audioFailure is not null) return audioFailure;
            if (confirmedSilent)
            {
                speech = new SpeechStyleProfile(
                    StyleMetric.Known(0m, MeasurementConfidence),
                    StyleMetric.Known(durationMicroseconds / 1_000m, MeasurementConfidence),
                    StyleMetric.Known(0m, MeasurementConfidence));
            }
            else
            {
                (speech, StyleReferenceAnalysisResult? speechFailure) = await AnalyzeSpeechAsync(
                    request.FilePath,
                    durationMicroseconds,
                    cancellationToken);
                if (speechFailure is not null) return speechFailure;
            }
        }
        IReadOnlyList<(long Timestamp, StyleReferenceFramePurpose Purpose)> frameSelections = SelectFrames(detection.Scenes);
        StyleCategory<MotionLevel> motion = await AnalyzeMotionAsync(request.FilePath, cancellationToken);
        if (cancellationToken.IsCancellationRequested) return Cancelled();
        StyleCategory<ExposureStyle> exposure = new(ExposureStyle.Unknown, 0m);
        StyleCategory<PaletteStyle> palette = new(PaletteStyle.Unknown, 0m);
        StyleCategory<CaptionLayout> captions = new(CaptionLayout.Unknown, 0m);
        StyleCategory<TransitionKind> transitions = detection.Scenes.Count > 1
            ? new StyleCategory<TransitionKind>(TransitionKind.Cut, MeasurementConfidence)
            : new StyleCategory<TransitionKind>(TransitionKind.Unknown, 0m);
        var provenance = ImmutableArray.CreateBuilder<StyleProfileProvenance>();
        provenance.Add(new StyleProfileProvenance("local-style-reference", "1.0.0", request.ReferenceSha256));
        provenance.Add(new StyleProfileProvenance("ffmpeg", ffmpegVersion!, request.ReferenceSha256));
        provenance.Add(new StyleProfileProvenance("ffprobe", ffprobeVersion!, request.ReferenceSha256));
        if (cvAnalyzer is not null)
        {
            StyleReferenceCvResult cvResult = await cvAnalyzer.AnalyzeAsync(
                new StyleReferenceCvRequest(
                    request.FilePath,
                    frameSelections.Select(selection => selection.Timestamp).ToArray(),
                    Math.Max(0, detection.Scenes.Count - 1)),
                cancellationToken);
            switch (cvResult)
            {
                case StyleReferenceCvResult.Cancelled cancelled:
                    return new StyleReferenceAnalysisResult.Cancelled(cancelled.ErrorCode, cancelled.ErrorMessage);
                case StyleReferenceCvResult.Failed failed:
                    return new StyleReferenceAnalysisResult.Failed(failed.ErrorCode, failed.ErrorMessage);
                case StyleReferenceCvResult.Succeeded succeeded:
                    exposure = succeeded.Analysis.Exposure;
                    palette = succeeded.Analysis.Palette;
                    captions = succeeded.Analysis.Captions;
                    transitions = succeeded.Analysis.Transitions;
                    provenance.Add(new StyleProfileProvenance(
                        "python-style-reference-cv",
                        succeeded.Analysis.AnalyzerVersion,
                        request.ReferenceSha256));
                    break;
            }
        }

        ImmutableArray<StyleReferenceFrame> frames = ImmutableArray<StyleReferenceFrame>.Empty;
        if (request.FrameOutputRoot is not null || request.FrameRelativeDirectory is not null)
        {
            if (request.FrameOutputRoot is null || request.FrameRelativeDirectory is null)
                return Failed("analysis.frame_path_invalid", "Both frame output root and relative directory are required.");
            StyleReferenceAnalysisResult? frameFailure;
            (frames, frameFailure) = await ExtractFramesAsync(
                request,
                probe.Metadata.VideoStreams[0].Width,
                probe.Metadata.VideoStreams[0].Height,
                frameSelections,
                cancellationToken);
            if (frameFailure is not null) return frameFailure;
        }

        var analysis = new StyleReferenceAnalysis(
            pacing,
            speech,
            new VisualStyleProfile(
                motion,
                exposure,
                palette,
                new StyleCategory<VisualHookKind>(VisualHookKind.Unknown, 0m)),
            new CaptionStyleProfile(captions),
            new TransitionStyleProfile(transitions),
            audio,
            provenance.ToImmutable(),
            frames);
        return new StyleReferenceAnalysisResult.Succeeded(analysis);
    }

    private async Task<(SpeechStyleProfile Profile, StyleReferenceAnalysisResult? Failure)> AnalyzeSpeechAsync(
        string filePath,
        long durationMicroseconds,
        CancellationToken cancellationToken)
    {
        StyleMetric unknown = StyleMetric.Unknown();
        if (audioActivityDetector is null)
            return (new SpeechStyleProfile(unknown, unknown, unknown), null);

        AudioActivityResult activity = await audioActivityDetector.DetectAsync(
            new AudioActivityRequest(filePath, durationMicroseconds),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested || activity.ErrorCode == "process.cancelled")
            return (new SpeechStyleProfile(unknown, unknown, unknown), Cancelled());
        if (activity.ErrorCode is not null)
            return (new SpeechStyleProfile(unknown, unknown, unknown), Failed(activity.ErrorCode, activity.ErrorMessage));

        decimal speechDurationMicroseconds = activity.SpeechWindows.Sum(window => (decimal)window.DurationMicroseconds);
        StyleMetric speechRatio = StyleMetric.Known(
            Math.Round(speechDurationMicroseconds / durationMicroseconds, 6),
            MeasurementConfidence);
        StyleMetric medianPause = activity.Pauses.Count == 0
            ? unknown
            : StyleMetric.Known(
                Percentile(activity.Pauses.Select(pause => pause.DurationMicroseconds / 1_000m).Order().ToArray(), 0.5m),
                MeasurementConfidence);

        if (!activity.HasUsefulSpeech)
        {
            return (new SpeechStyleProfile(
                speechRatio,
                medianPause,
                StyleMetric.Known(0m, MeasurementConfidence)), null);
        }
        if (whisperTranscriber is null)
            return (new SpeechStyleProfile(speechRatio, medianPause, unknown), null);

        TranscriptionResult transcription = await whisperTranscriber.TranscribeAsync(
            new TranscriptionRequest(filePath, durationMicroseconds),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested || transcription.ErrorCode == "process.cancelled")
            return (new SpeechStyleProfile(unknown, unknown, unknown), Cancelled());
        if (!transcription.IsSuccess)
            return (new SpeechStyleProfile(unknown, unknown, unknown), Failed(transcription.ErrorCode, transcription.ErrorMessage));

        int wordCount = transcription.Segments.Sum(segment => segment.Words.Length);
        StyleMetric wordsPerMinute = speechDurationMicroseconds <= 0m
            ? StyleMetric.Known(0m, MeasurementConfidence)
            : StyleMetric.Known(Math.Round(wordCount * 60_000_000m / speechDurationMicroseconds, 3), MeasurementConfidence);
        return (new SpeechStyleProfile(speechRatio, medianPause, wordsPerMinute), null);
    }

    private async Task<(AudioStyleProfile Profile, bool ConfirmedSilent, StyleReferenceAnalysisResult? Failure)> AnalyzeAudioAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        StyleMetric unknown = StyleMetric.Unknown();
        if (audioQualityAnalyzer is null)
            return (new AudioStyleProfile(unknown, unknown), false, null);

        OutputAudioQualityResult result = await audioQualityAnalyzer.AnalyzeAsync(
            new OutputAudioQualityRequest(filePath, processTimeout, maxOutputBytes),
            cancellationToken);
        if (cancellationToken.IsCancellationRequested || result.ErrorCode == "process.cancelled")
            return (new AudioStyleProfile(unknown, unknown), false, Cancelled());
        if (!result.IsSuccess)
            return (new AudioStyleProfile(unknown, unknown), false, Failed(result.ErrorCode, result.ErrorMessage));
        if (result.IsSilent)
            return (new AudioStyleProfile(unknown, unknown), true, null);

        StyleMetric loudness = result.IntegratedLoudnessLufs is >= AudioStyleProfile.MinimumTargetLoudnessLufs
            and <= AudioStyleProfile.MaximumTargetLoudnessLufs
            ? StyleMetric.Known(result.IntegratedLoudnessLufs.Value, MeasurementConfidence)
            : unknown;
        StyleMetric truePeak = result.TruePeakDbtp is >= AudioStyleProfile.MinimumTruePeakDbtp
            and <= AudioStyleProfile.MaximumAllowedTruePeakDbtp
            ? StyleMetric.Known(result.TruePeakDbtp.Value, MeasurementConfidence)
            : unknown;
        return (new AudioStyleProfile(loudness, truePeak), false, null);
    }

    private async Task<(ImmutableArray<StyleReferenceFrame> Frames, StyleReferenceAnalysisResult? Failure)> ExtractFramesAsync(
        StyleReferenceAnalysisRequest request,
        int sourceWidth,
        int sourceHeight,
        IReadOnlyList<(long Timestamp, StyleReferenceFramePurpose Purpose)> selections,
        CancellationToken cancellationToken)
    {
        if (!TryResolveOutputDirectory(
                request.FrameOutputRoot!,
                request.FrameRelativeDirectory!,
                out string outputDirectory))
            return (ImmutableArray<StyleReferenceFrame>.Empty,
                Failed("analysis.frame_path_invalid", "Frame output directory must remain inside the trusted root."));

        (int width, int height) = ScaledDimensions(sourceWidth, sourceHeight);
        string parentDirectory = Path.GetDirectoryName(outputDirectory)!;
        string stagingDirectory = Path.Combine(
            parentDirectory,
            $".{Path.GetFileName(outputDirectory)}.{Guid.NewGuid():N}.tmp");
        List<(string FileName, long Timestamp, StyleReferenceFramePurpose Purpose, string Sha256)> pending = [];

        try
        {
            Directory.CreateDirectory(parentDirectory);
            if (Directory.Exists(outputDirectory))
            {
                var existing = ImmutableArray.CreateBuilder<StyleReferenceFrame>();
                int existingIndex = 0;
                foreach ((long timestamp, StyleReferenceFramePurpose purpose) in selections.Distinct().Take(5))
                {
                    string fileName = $"{existingIndex:D3}-{purpose.ToString().ToLowerInvariant()}-{timestamp}.jpg";
                    string existingPath = Path.Combine(outputDirectory, fileName);
                    if (!File.Exists(existingPath) || new FileInfo(existingPath).Length == 0)
                        return (ImmutableArray<StyleReferenceFrame>.Empty,
                            Failed("analysis.frame_publish_conflict", "The published frame set is incomplete."));
                    await using FileStream stream = File.OpenRead(existingPath);
                    string sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
                    existing.Add(new StyleReferenceFrame(
                        fileName, timestamp, width, height, sha256, purpose));
                    existingIndex++;
                }
                return (existing.ToImmutable(), null);
            }
            Directory.CreateDirectory(stagingDirectory);
            int index = 0;
            foreach ((long timestamp, StyleReferenceFramePurpose purpose) in selections.Distinct().Take(5))
            {
                string fileName = $"{index:D3}-{purpose.ToString().ToLowerInvariant()}-{timestamp}.jpg";
                string stagingPath = Path.Combine(stagingDirectory, fileName);
                ProcessExecutionResult result = await processRunner.RunAsync(
                    new ProcessStartRequest(
                        ffmpegPath,
                        [
                            "-v", "error", "-nostdin", "-y",
                            "-ss", (timestamp / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture),
                            "-i", request.FilePath,
                            "-frames:v", "1",
                            "-vf", $"scale={width}:{height}",
                            "-c:v", "mjpeg", "-f", "image2", stagingPath
                        ],
                        processTimeout,
                        maxOutputBytes),
                    cancellationToken);
                if (!result.IsSuccess)
                {
                    StyleReferenceAnalysisResult failure = result.Status == ProcessExecutionStatus.Cancelled
                        ? new StyleReferenceAnalysisResult.Cancelled(
                            result.ErrorCode ?? "analysis.cancelled",
                            result.ErrorMessage ?? "Style reference analysis was cancelled.")
                        : Failed(result.ErrorCode, result.ErrorMessage);
                    return (ImmutableArray<StyleReferenceFrame>.Empty, failure);
                }
                if (!File.Exists(stagingPath) || new FileInfo(stagingPath).Length == 0)
                    return (ImmutableArray<StyleReferenceFrame>.Empty, Failed("analysis.frame_missing", "FFmpeg did not create a representative frame."));

                await using FileStream stream = File.OpenRead(stagingPath);
                string sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
                pending.Add((fileName, timestamp, purpose, sha256));
                index++;
            }

            Directory.Move(stagingDirectory, outputDirectory);

            var frames = ImmutableArray.CreateBuilder<StyleReferenceFrame>(pending.Count);
            foreach (var item in pending)
            {
                frames.Add(new StyleReferenceFrame(
                    item.FileName,
                    item.Timestamp,
                    width,
                    height,
                    item.Sha256,
                    item.Purpose));
            }
            return (frames.MoveToImmutable(), null);
        }
        catch (OperationCanceledException)
        {
            return (ImmutableArray<StyleReferenceFrame>.Empty,
                new StyleReferenceAnalysisResult.Cancelled("analysis.cancelled", "Style reference analysis was cancelled."));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (ImmutableArray<StyleReferenceFrame>.Empty,
                Failed("analysis.frame_publish_failed", exception.Message));
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool TryResolveOutputDirectory(string trustedRoot, string relativeDirectory, out string outputDirectory)
    {
        outputDirectory = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(trustedRoot)
                || string.IsNullOrWhiteSpace(relativeDirectory)
                || !Path.IsPathFullyQualified(trustedRoot)
                || Path.IsPathRooted(relativeDirectory)
                || relativeDirectory.Split(
                        [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                        StringSplitOptions.None)
                    .Any(segment => segment is "" or "." or ".." || segment.Contains(':')))
                return false;

            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedRoot));
            string candidate = Path.GetFullPath(Path.Combine(root, relativeDirectory));
            string prefix = root + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            string relative = Path.GetRelativePath(root, Path.GetDirectoryName(candidate)!);
            string current = root;
            foreach (string segment in relative.Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == ".") continue;
                current = Path.Combine(current, segment);
                if (Directory.Exists(current)
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            outputDirectory = candidate;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<StyleCategory<MotionLevel>> AnalyzeMotionAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        ProcessExecutionResult result = await processRunner.RunAsync(
            new ProcessStartRequest(
                ffmpegPath,
                [
                    "-v", "info", "-nostdin", "-i", filePath,
                    "-vf", "fps=2,signalstats,metadata=print", "-an", "-f", "null", "-"
                ],
                processTimeout,
                maxOutputBytes),
            cancellationToken);
        if (!result.IsSuccess || result.StandardErrorTruncated || result.StandardOutputTruncated)
            return new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m);

        decimal[] values = MotionMetric.Matches(result.StandardError + result.StandardOutput)
            .Select(match => decimal.TryParse(
                match.Groups["value"].Value,
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out decimal value) ? value : -1m)
            .Where(value => value >= 0m)
            .ToArray();
        if (values.Length == 0)
            return new StyleCategory<MotionLevel>(MotionLevel.Unknown, 0m);
        decimal average = values.Average();
        MotionLevel level = average < 2m ? MotionLevel.Low : average < 8m ? MotionLevel.Medium : MotionLevel.High;
        return new StyleCategory<MotionLevel>(level, MeasurementConfidence);
    }

    private async Task<(string? Version, StyleReferenceAnalysisResult? Failure)> ReadToolVersionAsync(
        string executablePath,
        string toolId,
        CancellationToken cancellationToken)
    {
        ProcessExecutionResult result = await processRunner.RunAsync(
            new ProcessStartRequest(
                executablePath,
                ["-version"],
                processTimeout,
                maxOutputBytes),
            cancellationToken);
        if (result.Status == ProcessExecutionStatus.Cancelled)
            return (null, Cancelled());
        if (!result.IsSuccess || result.StandardOutputTruncated)
            return (null, Failed(
                result.ErrorCode ?? "analysis.tool_version_failed",
                result.ErrorMessage ?? $"Could not read {toolId} version."));

        string? firstLine = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        string[] fields = firstLine?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (fields.Length < 3 || !string.Equals(fields[0], toolId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(fields[1], "version", StringComparison.OrdinalIgnoreCase))
            return (null, Failed("analysis.tool_version_invalid", $"{toolId} returned an invalid version line."));

        string version = string.Concat(fields[2].Select(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '+' or '-'
                ? character
                : '_'));
        if (version.Length is 0 or > 128)
            return (null, Failed("analysis.tool_version_invalid", $"{toolId} returned an invalid version token."));
        return (version, null);
    }

    private static IReadOnlyList<(long Timestamp, StyleReferenceFramePurpose Purpose)> SelectFrames(
        IReadOnlyList<Domain.Timeline.MasterRange> scenes)
    {
        var selections = new List<(long Timestamp, StyleReferenceFramePurpose Purpose)>
        {
            (scenes[0].StartMicroseconds + (scenes[0].DurationMicroseconds / 2), StyleReferenceFramePurpose.Opening)
        };
        selections.AddRange(scenes.Skip(1).Take(3).Select(scene =>
            (Math.Min(scene.EndMicroseconds - 1, scene.StartMicroseconds + 50_000), StyleReferenceFramePurpose.Transition)));
        if (scenes.Count > 1)
        {
            Domain.Timeline.MasterRange typical = scenes[scenes.Count / 2];
            selections.Add((typical.StartMicroseconds + (typical.DurationMicroseconds / 2), StyleReferenceFramePurpose.Typical));
        }
        return selections.Distinct().Take(5).ToArray();
    }

    private static (int Width, int Height) ScaledDimensions(int width, int height)
    {
        // Мелкое оформление текста теряется на 320 px; сохраняем детали без увеличения исходника.
        int maximumDimension = Math.Min(1280, Math.Max(width, height));
        if (width >= height)
            return (maximumDimension, Math.Max(2, (int)Math.Round(height * maximumDimension / (decimal)width) / 2 * 2));
        return (Math.Max(2, (int)Math.Round(width * maximumDimension / (decimal)height) / 2 * 2), maximumDimension);
    }

    private static decimal Percentile(decimal[] sortedValues, decimal percentile)
    {
        decimal position = (sortedValues.Length - 1) * percentile;
        int lower = (int)decimal.Floor(position);
        int upper = (int)decimal.Ceiling(position);
        if (lower == upper) return sortedValues[lower];
        decimal weight = position - lower;
        return sortedValues[lower] + ((sortedValues[upper] - sortedValues[lower]) * weight);
    }

    private static StyleReferenceAnalysisResult Failed(string? code, string? message) =>
        new StyleReferenceAnalysisResult.Failed(
            code ?? "analysis.style_reference_failed",
            message ?? "Style reference analysis failed.");

    private static StyleReferenceAnalysisResult Cancelled() =>
        new StyleReferenceAnalysisResult.Cancelled(
            "analysis.cancelled",
            "Style reference analysis was cancelled.");
}
