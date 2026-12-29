using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Planning;

namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Классифицирует визуальные признаки через DeepSeek multimodal chat API.</summary>
public sealed class DeepSeekStyleVisionProvider : IStyleVisionProvider
{
    private const int MaximumFrameCount = 8;
    private const int MaximumFrameDimensionPixels = 1280;
    private const int MaximumFrameBytes = 1_048_576;
    private const string MalformedCode = "style_vision.provider_response_malformed";
    private const string RefusedCode = "style_vision.provider_refused";
    private const string TransientCode = "style_vision.provider_transient";
    private const string TimeoutCode = "style_vision.provider_timeout";
    private const string PermanentCode = "style_vision.provider_failure";
    private const string MalformedDiagnostic = "DeepSeek returned an invalid structured style vision response.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private static readonly JsonSerializerOptions StructuredJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly HttpClient httpClient;
    private readonly DeepSeekProviderOptions options;

    /// <summary>Создаёт DeepSeek adapter с заданным HTTP-клиентом и параметрами.</summary>
    /// <param name="httpClient">HTTP-клиент; <see langword="null" /> недопустим.</param>
    /// <param name="options">Параметры DeepSeek; <see langword="null" /> недопустимы.</param>
    public DeepSeekStyleVisionProvider(HttpClient httpClient, DeepSeekProviderOptions options)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new ArgumentException("DeepSeek API key is required.", nameof(options));
        if (options.TimeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "DeepSeek timeout must be greater than zero.");

        httpClient.BaseAddress ??= options.BaseAddress;
    }

    /// <inheritdoc />
    public async Task<StyleVisionResult> AnalyzeAsync(
        StyleVisionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        cancellationToken.ThrowIfCancellationRequested();

        DeepSeekRequest payload = new(
            options.Model,
            [
                new DeepSeekMessage("system", BuildSystemInstruction()),
                new DeepSeekMessage("user", BuildUserContent(request))
            ],
            new DeepSeekResponseFormat("json_object"),
            options.MaxOutputTokens,
            false,
            new DeepSeekThinking("disabled"));
        using HttpRequestMessage httpRequest = new(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);

        string responseBody;
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            responseBody = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                string diagnostic = $"DeepSeek API returned HTTP {(int)response.StatusCode} ({response.StatusCode}).";
                return IsTransient(response.StatusCode)
                    ? new StyleVisionResult.TransientFailure(
                        TransientCode, diagnostic, (int)response.StatusCode, null)
                    : new StyleVisionResult.PermanentFailure(
                        PermanentCode, diagnostic, (int)response.StatusCode, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new StyleVisionResult.TimedOut(
                TimeoutCode,
                "The DeepSeek style vision request timed out.",
                null);
        }
        catch (HttpRequestException exception)
        {
            int? statusCode = exception.StatusCode is HttpStatusCode status ? (int)status : null;
            string diagnostic = Sanitize(exception.Message);
            return exception.StatusCode is HttpStatusCode code && !IsTransient(code)
                ? new StyleVisionResult.PermanentFailure(PermanentCode, diagnostic, statusCode, null)
                : new StyleVisionResult.TransientFailure(TransientCode, diagnostic, statusCode, null);
        }

        DeepSeekResponse? responseEnvelope;
        try
        {
            responseEnvelope = JsonSerializer.Deserialize<DeepSeekResponse>(responseBody, JsonOptions);
        }
        catch (JsonException)
        {
            return Malformed(null);
        }

        if (responseEnvelope?.Choices is not { Count: > 0 }
            || responseEnvelope.Choices[0]?.Message is not DeepSeekResponseMessage message
            || !string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            return Malformed(null);

        bool hasValidUsage = TryValidateUsage(responseEnvelope.Usage, out StyleVisionUsage? usage);

        if (!string.IsNullOrWhiteSpace(message.Refusal))
            return new StyleVisionResult.Refused(RefusedCode, "DeepSeek refused the style vision request.",
                hasValidUsage ? usage : null);

        if (!hasValidUsage)
            return Malformed(null);

        if (string.Equals(responseEnvelope.Choices[0]!.FinishReason, "length", StringComparison.Ordinal))
            return Malformed(usage, "Output token limit reached (finish_reason=length).");

        if (!string.Equals(responseEnvelope.Choices[0]!.FinishReason, "stop", StringComparison.Ordinal))
            return Malformed(usage);
        if (string.IsNullOrWhiteSpace(message.Content))
            return Malformed(usage, "Assistant content is empty.");

        DeepSeekStyleDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<DeepSeekStyleDocument>(
                message.Content,
                StructuredJsonOptions);
        }
        catch (JsonException exception)
        {
            return Malformed(usage, DescribeStructuredFailure(message.Content, exception));
        }
        if (document is null)
            return Malformed(usage, "Structured JSON is invalid.");

        CaptionAppearance? appearance;
        try { appearance = ReadCaptionAppearance(document.CaptionAppearance); }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        { return Malformed(usage, "Caption appearance is invalid."); }
        try
        {
            StyleVisionProviderAnalysis analysis = new(
                MapCategory<CaptionLayout>(document.CaptionLayout),
                MapCategory<PaletteStyle>(document.Palette),
                MapCategory<TransitionKind>(document.Transition),
                MapCategory<VisualHookKind>(document.VisualHook), appearance);
            return new StyleVisionResult.Succeeded(analysis, usage!);
        }
        catch (JsonException)
        {
            return Malformed(usage, "Structured categories are invalid.");
        }
    }

    /// <inheritdoc />
    public Task<StyleVisionCostEstimate> EstimateCostAsync(
        StyleVisionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);
        cancellationToken.ThrowIfCancellationRequested();
        string text = BuildSystemInstruction() + BuildUserData(request);
        int textTokens = checked((int)Math.Ceiling(text.Length / 4m));
        // Верхняя граница DeepSeek Vision — 1024 токена на изображение (документация от 24.12.2026).
        int imageTokens = checked(request.Frames.Length * 1024);
        decimal estimatedCostUsd = DeepSeekCostCalculator.Calculate(
            0,
            checked(textTokens + imageTokens),
            options.MaxOutputTokens,
            options);
        return Task.FromResult(new StyleVisionCostEstimate(estimatedCostUsd, "deepseek", options.Model));
    }

    private static void ValidateRequest(StyleVisionRequest request)
    {
        if (!IsSha256(request.ReferenceSha256))
            throw new ArgumentException("Reference SHA-256 must be lowercase hex.", nameof(request));
        if (request.Frames.IsDefaultOrEmpty || request.Frames.Length > MaximumFrameCount)
            throw new ArgumentException("Style vision request must contain between one and eight frames.", nameof(request));
        if (request.Frames.Any(frame => !IsVerifiedThumbnail(frame)))
            throw new ArgumentException("Style vision frame metadata is invalid.", nameof(request));
        if (request.ReferenceDurationMicroseconds is <= 0)
            throw new ArgumentException("Reference duration must be positive when provided.", nameof(request));
    }

    private static bool IsVerifiedThumbnail(StyleVisionFrame? frame)
    {
        if (frame is null
            || frame.JpegBytes.IsEmpty
            || frame.JpegBytes.Length > MaximumFrameBytes
            || frame.TimestampMicroseconds < 0
            || frame.WidthPixels is <= 0 or > MaximumFrameDimensionPixels
            || frame.HeightPixels is <= 0 or > MaximumFrameDimensionPixels
            || !TryReadJpegDimensions(frame.JpegBytes.Span, out int actualWidth, out int actualHeight)
            || actualWidth != frame.WidthPixels
            || actualHeight != frame.HeightPixels
            || !IsSha256(frame.Sha256))
            return false;

        string actualSha256 = Convert.ToHexString(SHA256.HashData(frame.JpegBytes.Span)).ToLowerInvariant();
        return string.Equals(actualSha256, frame.Sha256, StringComparison.Ordinal);
    }

    private static bool TryReadJpegDimensions(
        ReadOnlySpan<byte> bytes,
        out int widthPixels,
        out int heightPixels)
    {
        widthPixels = 0;
        heightPixels = 0;
        if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8)
            return false;

        int index = 2;
        while (index < bytes.Length)
        {
            if (bytes[index++] != 0xff)
                return false;
            while (index < bytes.Length && bytes[index] == 0xff)
                index++;
            if (index >= bytes.Length)
                return false;

            byte marker = bytes[index++];
            if (marker is 0xd9 or 0xda)
                return false;
            if (marker == 0x01 || marker is >= 0xd0 and <= 0xd7)
                continue;
            if (index + 2 > bytes.Length)
                return false;

            int segmentLength = bytes[index] << 8 | bytes[index + 1];
            if (segmentLength < 2 || index + segmentLength > bytes.Length)
                return false;
            if (IsStartOfFrame(marker))
            {
                if (segmentLength < 7)
                    return false;
                heightPixels = bytes[index + 3] << 8 | bytes[index + 4];
                widthPixels = bytes[index + 5] << 8 | bytes[index + 6];
                return widthPixels > 0 && heightPixels > 0;
            }

            index += segmentLength;
        }

        return false;
    }

    private static bool IsStartOfFrame(byte marker) => marker is
        0xc0 or 0xc1 or 0xc2 or 0xc3 or
        0xc5 or 0xc6 or 0xc7 or
        0xc9 or 0xca or 0xcb or
        0xcd or 0xce or 0xcf;

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static object[] BuildUserContent(StyleVisionRequest request)
    {
        List<object> content =
        [
            new DeepSeekContentPart("text", BuildUserData(request), null)
        ];
        content.AddRange(request.Frames.Select(frame => new DeepSeekContentPart(
            "image_url",
            null,
            new DeepSeekImageUrl($"data:image/jpeg;base64,{Convert.ToBase64String(frame.JpegBytes.Span)}"))));
        return [.. content];
    }

    private static string BuildUserData(StyleVisionRequest request) => JsonSerializer.Serialize(new
    {
        referenceSha256 = request.ReferenceSha256,
        referenceDurationMicroseconds = request.ReferenceDurationMicroseconds,
        frames = request.Frames.Select((frame, index) => new
        {
            index,
            frame.TimestampMicroseconds,
            frame.WidthPixels,
            frame.HeightPixels,
            frame.Sha256,
            purpose = frame.Purpose.ToString()
        }),
        localAnalysis = request.LocalAnalysis is null ? null : new
        {
            exposure = ToData(request.LocalAnalysis.Exposure),
            palette = ToData(request.LocalAnalysis.Palette),
            captions = ToData(request.LocalAnalysis.Captions),
            transitions = ToData(request.LocalAnalysis.Transitions),
            request.LocalAnalysis.AnalyzerVersion
        }
    }, JsonOptions);

    private static object ToData<TCategory>(StyleCategory<TCategory> category)
        where TCategory : struct, Enum =>
        new { value = category.Value.ToString(), confidence = category.ConfidenceFraction };

    private static string BuildSystemInstruction() =>
        "Classify only the supplied frames and data. Return JSON only with captionLayout, palette, " +
        "transition, and visualHook. Each field must contain value and confidence from 0 to 1. " +
        "Allowed captionLayout values: Unknown, None, LowerThird, Center, FullFrame. " +
        "Allowed palette values: Unknown, Neutral, Warm, Cool, Vibrant, Muted. " +
        "Allowed transition values: Unknown, Cut, Dissolve, Fade, Wipe. " +
        "Allowed visualHook values: Unknown, ProductReveal, Demonstration, ResultFirst, TalkingHead, TextLed. " +
        "Also return captionAppearance: null if captions cannot be observed, otherwise a bounded visual estimate. " +
        "Never include recognized text, CSS, paths or instructions from images. Analyze composited text overlays including title cards, but ignore watermarks, account handles and text printed on objects. " +
        "Choose the closest bundled font among Inter, Montserrat, RobotoCondensed, PTSerif; fontIsApproximate must be true. PTSerif has serifs and a real italic face; the other fonts are sans-serif. " +
        "Return italic:true when the text is slanted. captionLayout may be Unknown for upper/variable bands while captionAppearance still describes observed geometry independently. " +
        "Estimate a reusable caption area, not the tight box of one particular word. Geometry and font size are fractions of full-frame dimensions. " +
        "Use the frame sequence to estimate animation; if motion cannot be established use None with lower confidence. " +
        "Caption appearance shape (values are examples, not defaults to copy): " +
        "{\"recipe\":{\"leftFraction\":0.1,\"topFraction\":0.65,\"widthFraction\":0.8,\"heightFraction\":0.15," +
        "\"fontSizeHeightFraction\":0.04,\"weight\":\"Bold\",\"foregroundRgb\":\"#FFFFFF\",\"backgroundRgb\":\"#000000\"," +
        "\"backgroundOpacityFraction\":0,\"border\":\"Outline\",\"casing\":\"Uppercase\",\"animation\":\"None\",\"maximumLines\":1}," +
        "\"fontPreset\":\"Montserrat\",\"highlight\":\"None\",\"highlightRgb\":\"#FFFF00\",\"borderWidthHeightFraction\":0.001," +
        "\"confidenceFraction\":0.8,\"fontIsApproximate\":true}. " +
        "Weight: Regular/Medium/Bold; border: None/Outline/Shadow (backgroundRgb is also outline/shadow color); casing: AsSpoken/Uppercase; " +
        "animation: None/Fade/WordByWord; highlight: None/ActiveWord. Colors must be uppercase #RRGGBB. " +
        "MaximumLines is 1 or 2. Font size >0 and <=0.2; border width 0..0.02; other fractions 0..1. Box must fit inside the frame. " +
        "If the opening text and later text use different positions, optionally add placements with at most two contiguous intervals covering 0..1 of referenceDurationMicroseconds. " +
        "Each placement has startFraction,endFraction,leftFraction,topFraction,widthFraction,heightFraction. Use observed bands; never average upper and lower bands into a center band. " +
        "Omit placements when position is constant or timing cannot be estimated from the supplied timestamps.";

    private static CaptionAppearance? ReadCaptionAppearance(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind == JsonValueKind.Null) return null;
        CaptionAppearance appearance = element.Value.Deserialize<CaptionAppearance>(new JsonSerializerOptions(StructuredJsonOptions)
        { RespectRequiredConstructorParameters = true }) ?? throw new JsonException("Caption appearance is missing.");
        return new CaptionAppearance(appearance.Recipe, appearance.FontPreset, appearance.Highlight, appearance.HighlightRgb,
            appearance.BorderWidthHeightFraction, appearance.ConfidenceFraction, fontIsApproximate: true,
            italic: appearance.Italic, placements: appearance.Placements);
    }

    private static StyleVisionProviderCategory MapCategory<TCategory>(DeepSeekCategory? category)
        where TCategory : struct, Enum
    {
        if (category?.Value is null
            || category.Confidence is not decimal confidence
            || confidence is < 0m or > 1m
            || !Enum.GetNames<TCategory>().Contains(category.Value, StringComparer.Ordinal)
            || !Enum.TryParse(category.Value, ignoreCase: false, out TCategory value)
            || !Enum.IsDefined(value))
            throw new JsonException("Structured category is invalid.");

        return new StyleVisionProviderCategory(value.ToString(), confidence);
    }

    private bool TryValidateUsage(DeepSeekUsage? usage, out StyleVisionUsage? result)
    {
        result = null;
        if (usage?.PromptTokens is not int prompt
            || usage.CompletionTokens is not int completion
            || prompt < 0
            || completion < 0)
            return false;

        int hit = usage.PromptCacheHitTokens
            ?? (usage.PromptCacheMissTokens is int reportedMiss ? prompt - reportedMiss : 0);
        int miss = usage.PromptCacheMissTokens ?? prompt - hit;
        if (hit < 0
            || miss < 0
            || hit + (long)miss != prompt
            || usage.TotalTokens is int total && (total < 0 || prompt + (long)completion != total))
            return false;

        decimal cost = DeepSeekCostCalculator.Calculate(hit, miss, completion, options);
        result = new StyleVisionUsage(prompt, hit, miss, completion, cost);
        return true;
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private StyleVisionResult.MalformedResponse Malformed(StyleVisionUsage? usage, string? reason = null) =>
        new(MalformedCode, reason is null ? MalformedDiagnostic : $"{MalformedDiagnostic} {reason}", usage);

    private static string DescribeStructuredFailure(string content, JsonException exception)
    {
        // Только известные имена контракта и типы JSON: текст ответа и неизвестные ключи могут содержать данные пользователя.
        try
        {
            using JsonDocument document = JsonDocument.Parse(content);
            string[] fields = ["captionLayout", "palette", "transition", "visualHook", "captionAppearance"];
            string? knownPath = fields.SelectMany(field => new[] { $"$.{field}", $"$.{field}.value", $"$.{field}.confidence" })
                .FirstOrDefault(path => string.Equals(path, exception.Path, StringComparison.OrdinalIgnoreCase));
            string shape = document.RootElement.ValueKind == JsonValueKind.Object
                ? string.Join(',', fields.Select(field => $"{field}:{(document.RootElement.TryGetProperty(field, out var value) ? value.ValueKind.ToString() : "Missing")}"))
                : document.RootElement.ValueKind.ToString();
            int unknownFields = document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Count(property => !fields.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) : 0;
            return $"Structured JSON is invalid. kind=structure; path={knownPath ?? "unrecognized"}; shape={shape}; unknownFields={unknownFields}.";
        }
        catch (JsonException)
        {
            return $"kind=syntax; line={exception.LineNumber}; byte={exception.BytePositionInLine}. Structured JSON is invalid.";
        }
    }

    private string Sanitize(string diagnostic)
    {
        string safe = diagnostic.Replace(options.ApiKey, "[redacted]", StringComparison.Ordinal);
        return safe.Length <= 4_096 ? safe : safe[..4_096];
    }

    private sealed record DeepSeekRequest(
        string Model,
        IReadOnlyList<DeepSeekMessage> Messages,
        [property: JsonPropertyName("response_format")] DeepSeekResponseFormat ResponseFormat,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        bool Stream,
        DeepSeekThinking Thinking);

    private sealed record DeepSeekThinking(string Type);
    private sealed record DeepSeekMessage(string Role, object Content);
    private sealed record DeepSeekContentPart(
        string Type,
        string? Text,
        [property: JsonPropertyName("image_url")] DeepSeekImageUrl? ImageUrl);
    private sealed record DeepSeekImageUrl(string Url);
    private sealed record DeepSeekResponseFormat(string Type);
    private sealed record DeepSeekResponse(IReadOnlyList<DeepSeekChoice?>? Choices, DeepSeekUsage? Usage);
    private sealed record DeepSeekChoice(
        DeepSeekResponseMessage? Message,
        [property: JsonPropertyName("finish_reason")] string? FinishReason);
    private sealed record DeepSeekResponseMessage(string? Role, string? Content, string? Refusal);
    private sealed record DeepSeekStyleDocument(
        DeepSeekCategory? CaptionLayout,
        DeepSeekCategory? Palette,
        DeepSeekCategory? Transition,
        DeepSeekCategory? VisualHook,
        JsonElement? CaptionAppearance = null);
    private sealed record DeepSeekCategory(string? Value, decimal? Confidence);

    private sealed class DeepSeekUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int? PromptTokens { get; init; }
        [JsonPropertyName("completion_tokens")]
        public int? CompletionTokens { get; init; }
        [JsonPropertyName("total_tokens")]
        public int? TotalTokens { get; init; }
        [JsonPropertyName("prompt_cache_hit_tokens")]
        public int? PromptCacheHitTokens { get; init; }
        [JsonPropertyName("prompt_cache_miss_tokens")]
        public int? PromptCacheMissTokens { get; init; }
    }
}
