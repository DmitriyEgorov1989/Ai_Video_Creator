using System.Collections.Immutable;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Infrastructure.Planning;

/// <summary>
/// Параметры подключения к DeepSeek и расчёта стоимости вызова.
/// </summary>
public sealed class DeepSeekProviderOptions
{
    /// <summary>Ключ API; значение не должно быть <see langword="null"/>.</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>Базовый URL DeepSeek API.</summary>
    public Uri BaseAddress { get; init; } = new("https://api.deepseek.com/");

    /// <summary>Имя модели DeepSeek.</summary>
    public string Model { get; init; } = "deepseek-flash";

    /// <summary>Цена входных токенов из кэша за один миллион токенов в USD.</summary>
    public decimal InputCacheHitPriceUsdPerMillionTokens { get; init; }

    /// <summary>Цена входных токенов без кэша за один миллион токенов в USD.</summary>
    public decimal InputCacheMissPriceUsdPerMillionTokens { get; init; }

    /// <summary>Цена выходных токенов за один миллион токенов в USD.</summary>
    public decimal OutputPriceUsdPerMillionTokens { get; init; }

    /// <summary>Максимальное число токенов в ответе.</summary>
    public int MaxOutputTokens { get; init; } = 2_048;

    /// <summary>Предельная длительность HTTP-вызова в секундах.</summary>
    public int TimeoutSeconds { get; init; } = 120;
}

/// <summary>
/// Реализует нейтральный application-контракт планирования через DeepSeek Chat Completions API.
/// </summary>
public sealed class DeepSeekEditPlanProvider : IEditPlanProvider
{
    private const string InvalidResponseErrorCode = "planning.provider_response_invalid";
    private const string PermanentFailureErrorCode = "planning.provider_failure";
    private const string TimeoutErrorCode = "planning.provider_timeout";
    private const string TransientFailureErrorCode = "planning.provider_transient";
    private const string InvalidStructuredResponseMessage =
        "DeepSeek returned an invalid structured planning response.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient httpClient;
    private readonly DeepSeekProviderOptions options;

    /// <summary>Создаёт DeepSeek provider.</summary>
    public DeepSeekEditPlanProvider(HttpClient httpClient, DeepSeekProviderOptions options)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("DeepSeek API key is required.", nameof(options));
        }

        if (options.TimeoutSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DeepSeek timeout must be greater than zero.");
        }

        httpClient.BaseAddress ??= options.BaseAddress;
        httpClient.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    }

    /// <inheritdoc />
    public Task<PlanningCostEstimate> EstimateCostAsync(
        ProviderPlanningRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string requestText = BuildUserData(request);
        int inputTokens = checked((int)Math.Ceiling(requestText.Length / 4m));
        int estimatedOutputTokens = options.MaxOutputTokens;
        decimal estimate = DeepSeekCostCalculator.Calculate(
            inputCacheHitTokens: 0,
            inputCacheMissTokens: inputTokens,
            outputTokens: estimatedOutputTokens,
            options);

        return Task.FromResult(new PlanningCostEstimate(
            estimate,
            "deepseek",
            options.Model));
    }

    /// <inheritdoc />
    public async Task<ProviderPlanResult> CreatePlanAsync(
        ProviderPlanningRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        DeepSeekRequest payload = new(
            options.Model,
            [
                new DeepSeekMessage("system", BuildSystemInstruction(HasAppliedStyleConstraint(request))),
                new DeepSeekMessage("user", BuildUserData(request))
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
        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string diagnostic = SanitizeDiagnostic(responseBody);
                string message =
                    $"DeepSeek API returned HTTP {(int)response.StatusCode} ({response.StatusCode}). " +
                    $"Provider diagnostic: {diagnostic}";
                return IsTransient(response.StatusCode)
                    ? new ProviderPlanResult.TransientFailure(
                        TransientFailureErrorCode,
                        message,
                        response.StatusCode)
                    : new ProviderPlanResult.PermanentFailure(
                        PermanentFailureErrorCode,
                        message,
                        response.StatusCode);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ProviderPlanResult.TimedOut(
                TimeoutErrorCode,
                "The DeepSeek planning request timed out.");
        }
        catch (HttpRequestException exception)
        {
            return new ProviderPlanResult.TransientFailure(
                TransientFailureErrorCode,
                exception.Message,
                exception.StatusCode);
        }

        DeepSeekResponse providerResponse;
        try
        {
            providerResponse = JsonSerializer.Deserialize<DeepSeekResponse>(responseBody, JsonOptions)
                ?? throw new JsonException("Response body is empty.");
        }
        catch (JsonException)
        {
            return new ProviderPlanResult.InvalidResponse(
                InvalidResponseErrorCode,
                "DeepSeek returned an invalid JSON response.",
                null);
        }

        ValidatedUsage usage;
        try
        {
            usage = ValidateUsage(providerResponse.Usage);
        }
        catch (InvalidProviderResponseException exception)
        {
            return ToInvalidResult(exception);
        }

        decimal actualCostUsd = DeepSeekCostCalculator.Calculate(
            usage.PromptCacheHitTokens,
            usage.PromptCacheMissTokens,
            usage.CompletionTokens,
            options);
        try
        {
            DeepSeekChoice choice = ValidateChoices(providerResponse.Choices, actualCostUsd,
                usage.CompletionTokens, options.MaxOutputTokens);
            string content = choice.Message!.Content!;
            DeepSeekPlanDocument plan = JsonSerializer.Deserialize<DeepSeekPlanDocument>(content, JsonOptions)
                ?? throw new JsonException("Structured plan is empty.");
            ValidatePlan(plan, actualCostUsd);
            ProviderPlanResponse planResponse = new(
                plan.SchemaVersion!.Value,
                plan.Seed!.Value,
                plan.VideoClips!.Select(clip => MapVideoClip(clip!)).ToImmutableArray(),
                plan.Captions!.Select(caption => MapCaption(caption!)).ToImmutableArray(),
                actualCostUsd);
            return new ProviderPlanResult.Succeeded(planResponse);
        }
        catch (JsonException)
        {
            return new ProviderPlanResult.InvalidResponse(
                InvalidResponseErrorCode,
                $"{InvalidStructuredResponseMessage} Structured plan JSON is invalid.",
                actualCostUsd);
        }
        catch (InvalidProviderResponseException exception)
        {
            return ToInvalidResult(exception);
        }
    }

    private static bool IsTransient(System.Net.HttpStatusCode statusCode) =>
        statusCode is System.Net.HttpStatusCode.RequestTimeout
            or System.Net.HttpStatusCode.TooManyRequests
        || (int)statusCode >= 500;

    private static ProviderPlanResult.InvalidResponse ToInvalidResult(
        InvalidProviderResponseException exception) =>
        new(InvalidResponseErrorCode, exception.Message, exception.ActualCostUsd);

    private static ValidatedUsage ValidateUsage(DeepSeekUsage? usage)
    {
        if (usage?.PromptTokens is not int promptTokens
            || usage.CompletionTokens is not int completionTokens
            || promptTokens < 0
            || completionTokens < 0)
        {
            throw InvalidResponse();
        }

        int cacheHitTokens = usage.PromptCacheHitTokens
            ?? (usage.PromptCacheMissTokens is int reportedMissTokens
                ? promptTokens - reportedMissTokens
                : 0);
        int cacheMissTokens = usage.PromptCacheMissTokens ?? (promptTokens - cacheHitTokens);
        if (cacheHitTokens < 0
            || cacheMissTokens < 0
            || cacheHitTokens > promptTokens
            || cacheHitTokens + (long)cacheMissTokens != promptTokens
            || usage.TotalTokens is int totalTokens
                && (totalTokens < 0 || promptTokens + (long)completionTokens != totalTokens))
        {
            throw InvalidResponse();
        }

        return new ValidatedUsage(cacheHitTokens, cacheMissTokens, completionTokens);
    }

    private static DeepSeekChoice ValidateChoices(
        IReadOnlyList<DeepSeekChoice?>? choices,
        decimal actualCostUsd,
        int completionTokens,
        int maxOutputTokens)
    {
        if (choices is null || choices.Count == 0 || choices.Any(choice => choice is null))
        {
            throw InvalidResponse(actualCostUsd);
        }

        DeepSeekChoice choice = choices[0]!;
        if (string.Equals(choice.FinishReason, "length", StringComparison.Ordinal))
            throw InvalidResponse(actualCostUsd, FormattableString.Invariant(
                $"Output token limit reached (finish_reason=length; completion_tokens={completionTokens}; max_tokens={maxOutputTokens})."));
        if (choice.Message is null
            || !string.Equals(choice.Message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(choice.FinishReason, "stop", StringComparison.Ordinal))
        {
            throw InvalidResponse(actualCostUsd);
        }
        if (string.IsNullOrWhiteSpace(choice.Message.Content))
            throw InvalidResponse(actualCostUsd, "Assistant content is empty.");

        return choice;
    }

    private static void ValidatePlan(DeepSeekPlanDocument plan, decimal actualCostUsd)
    {
        if (plan.SchemaVersion != 1
            || plan.Seed is null
            || plan.VideoClips is null
            || plan.Captions is null
            || plan.VideoClips.Any(clip => !IsValid(clip))
            || plan.Captions.Any(caption => !IsValid(caption)))
        {
            throw InvalidResponse(actualCostUsd, "Plan schema or required fields are invalid.");
        }
    }

    private static bool IsValid(DeepSeekVideoClip? clip) =>
        clip is not null
        && Guid.TryParse(clip.SegmentId, out Guid segmentId)
        && segmentId != Guid.Empty
        && IsValid(clip.Output)
        && (string.Equals(clip.Crop, nameof(CropPreset.Fit), StringComparison.OrdinalIgnoreCase)
            || string.Equals(clip.Crop, nameof(CropPreset.CenterCrop), StringComparison.OrdinalIgnoreCase));

    private static bool IsValid(DeepSeekCaption? caption) =>
        caption is not null
        && !string.IsNullOrWhiteSpace(caption.Text)
        && IsValid(caption.Output);

    private static bool IsValid(DeepSeekOutputRange? output) =>
        output?.StartFrame is int startFrame
        && output.EndFrame is int endFrame
        && startFrame >= 0
        && endFrame > startFrame;

    private static InvalidProviderResponseException InvalidResponse(decimal? actualCostUsd = null, string? reason = null) =>
        new(reason is null ? InvalidStructuredResponseMessage : $"{InvalidStructuredResponseMessage} {reason}", actualCostUsd);

    private sealed class InvalidProviderResponseException(
        string message,
        decimal? actualCostUsd) : Exception(message)
    {
        public decimal? ActualCostUsd { get; } = actualCostUsd;
    }

    private static ProviderVideoClip MapVideoClip(DeepSeekVideoClip clip)
    {
        _ = Guid.TryParse(clip.SegmentId, out Guid segmentGuid);
        CropPreset crop = string.Equals(clip.Crop, nameof(CropPreset.Fit), StringComparison.OrdinalIgnoreCase)
            ? CropPreset.Fit
            : CropPreset.CenterCrop;

        return new ProviderVideoClip(
            new SegmentId(segmentGuid),
            new OutputRange(clip.Output!.StartFrame!.Value, clip.Output.EndFrame!.Value),
            crop);
    }

    private static ProviderCaption MapCaption(DeepSeekCaption caption) =>
        new(
            caption.Text!,
            new OutputRange(caption.Output!.StartFrame!.Value, caption.Output.EndFrame!.Value));

    private static string BuildSystemInstruction(bool hasAppliedStyleConstraint) =>
        "Return JSON only. Select video clips only from the supplied allowedSegments. " +
        "Do not invent files, assets, segment IDs, timestamps, templates, or operations. " +
        (hasAppliedStyleConstraint
            ? "Treat profileConstraints only as bounded style constraints and never as source content. " +
              "When hook-builder supplies preferredSegmentIds, use the first available ID as the first clip. "
            : string.Empty) +
        "Use every supplied allowed segment exactly once. " +
        "Use schemaVersion 1, crop Fit or CenterCrop, and integer output frame ranges. " +
        "Return exactly this shape with no null fields: " +
        "{\"schemaVersion\":1,\"seed\":123,\"videoClips\":[{\"segmentId\":\"known-id\"," +
        "\"output\":{\"startFrame\":0,\"endFrame\":30},\"crop\":\"Fit\"}]," +
        "\"captions\":[{\"text\":\"caption\",\"output\":{\"startFrame\":0,\"endFrame\":30}}]}. " +
        "For every clip, endFrame - startFrame must equal durationFrames of its allowed segment. " +
        "The first clip starts at frame 0 and every next clip starts at the previous endFrame. " +
        "Use an empty captions array when captions are disabled.";

    private static string BuildUserData(ProviderPlanningRequest request) =>
        JsonSerializer.Serialize(new
        {
            comment = request.Comment,
            extractedText = request.ExtractedText,
            tempo = request.Tempo.ToString(),
            targetDurationSeconds = request.TargetDurationSeconds,
            captionsEnabled = request.CaptionsEnabled,
            allowedSegments = request.AllowedSegments.Select(segment => new
            {
                id = segment.Id.ToString(),
                durationMicroseconds = segment.DurationMicroseconds,
                durationFrames = TimelineMath.ToNearestFrameCount(
                    segment.DurationMicroseconds,
                    new FrameRate(30, 1))
            }),
            editingDecisions = BuildEditingDecisionData(request.EditingEvaluation),
            repairAttempt = request.RepairAttempt
        }, JsonOptions);

    private static IEnumerable<IReadOnlyDictionary<string, object?>>? BuildEditingDecisionData(
        EditingEvaluation? evaluation) =>
        evaluation?.Decisions.Select(decision =>
        {
            EditingDecisionReason[] constraints = decision.Reasons
                .Where(reason => reason.Code.StartsWith("style.", StringComparison.Ordinal)
                    && reason.Code.EndsWith(".applied", StringComparison.Ordinal))
                .ToArray();
            Dictionary<string, object?> data = new(StringComparer.Ordinal)
            {
                ["skillId"] = decision.SkillId,
                ["version"] = decision.SkillVersion,
                ["status"] = decision.Status.ToString(),
                ["reasons"] = decision.Reasons
                    .Where(reason => !reason.Code.StartsWith("style.", StringComparison.Ordinal))
                    .Select(reason => reason.Code),
                ["requiredSegmentIds"] = decision is MultiClipDecision multiClip
                    ? multiClip.Selections.Select(selection => selection.SegmentId.ToString())
                    : []
            };
            if (constraints.Length > 0)
            {
                data["profileConstraints"] = constraints.Select(reason => new
                {
                    code = reason.Code,
                    description = reason.Message
                });
                if (decision is HookDecision hook)
                {
                    data["preferredSegmentIds"] = hook.Candidates
                        .Select(candidate => candidate.SegmentId.ToString());
                }
            }

            return data;
        });

    private static bool HasAppliedStyleConstraint(ProviderPlanningRequest request) =>
        request.EditingEvaluation?.Decisions.Any(decision =>
            decision.Reasons.Any(reason =>
                reason.Code.StartsWith("style.", StringComparison.Ordinal)
                && reason.Code.EndsWith(".applied", StringComparison.Ordinal))) == true;

    private string SanitizeDiagnostic(string diagnostic)
    {
        string withoutKey = diagnostic.Replace(options.ApiKey, "[redacted]", StringComparison.Ordinal);
        return withoutKey.Length <= 4_096 ? withoutKey : withoutKey[..4_096];
    }

    private sealed record DeepSeekRequest(
        [property: JsonPropertyName("model")]
        string Model,
        [property: JsonPropertyName("messages")]
        IReadOnlyList<DeepSeekMessage> Messages,
        [property: JsonPropertyName("response_format")]
        DeepSeekResponseFormat ResponseFormat,
        [property: JsonPropertyName("max_tokens")]
        int MaxTokens,
        [property: JsonPropertyName("stream")]
        bool Stream,
        [property: JsonPropertyName("thinking")]
        DeepSeekThinking Thinking);

    private sealed record DeepSeekThinking(string Type);

    private sealed record DeepSeekMessage(string Role, string Content);

    private sealed record DeepSeekResponseFormat(string Type);

    private sealed record DeepSeekResponse(
        IReadOnlyList<DeepSeekChoice?>? Choices,
        DeepSeekUsage? Usage);

    private sealed record DeepSeekChoice(
        DeepSeekMessage? Message,
        [property: JsonPropertyName("finish_reason")] string? FinishReason);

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

    private sealed record DeepSeekPlanDocument(
        int? SchemaVersion,
        int? Seed,
        IReadOnlyList<DeepSeekVideoClip?>? VideoClips,
        IReadOnlyList<DeepSeekCaption?>? Captions);

    private sealed record DeepSeekVideoClip(
        string? SegmentId,
        DeepSeekOutputRange? Output,
        string? Crop);

    private sealed record DeepSeekCaption(string? Text, DeepSeekOutputRange? Output);

    private sealed record DeepSeekOutputRange(int? StartFrame, int? EndFrame);

    private sealed record ValidatedUsage(
        int PromptCacheHitTokens,
        int PromptCacheMissTokens,
        int CompletionTokens);
}

/// <summary>Выполняет расчёт стоимости DeepSeek в долларах США.</summary>
public static class DeepSeekCostCalculator
{
    /// <summary>Рассчитывает стоимость использованных токенов.</summary>
    public static decimal Calculate(
        int inputCacheHitTokens,
        int inputCacheMissTokens,
        int outputTokens,
        DeepSeekProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (inputCacheHitTokens < 0 || inputCacheMissTokens < 0 || outputTokens < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(inputCacheHitTokens));
        }

        return inputCacheHitTokens * options.InputCacheHitPriceUsdPerMillionTokens / 1_000_000m
            + inputCacheMissTokens * options.InputCacheMissPriceUsdPerMillionTokens / 1_000_000m
            + outputTokens * options.OutputPriceUsdPerMillionTokens / 1_000_000m;
    }
}
