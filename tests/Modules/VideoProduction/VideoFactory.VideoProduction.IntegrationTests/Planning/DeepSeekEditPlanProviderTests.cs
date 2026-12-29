using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Infrastructure.Planning;

namespace VideoFactory.VideoProduction.IntegrationTests.Planning;

public sealed class DeepSeekEditPlanProviderTests
{
    [Fact]
    public async Task TruncatedPlanningResponseReportsTokenBudgetWithoutExposingContent()
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId))!;
        response["choices"]![0]!["finish_reason"] = "length";
        response["choices"]![0]!["message"]!["content"] = "private-response-marker";
        response["usage"]!["completion_tokens"] = 2048;
        response["usage"]!["total_tokens"] = 2058;
        using HttpClient client = new(new CapturingHandler(response.ToJsonString())) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        var result = Assert.IsType<ProviderPlanResult.InvalidResponse>(
            await provider.CreatePlanAsync(CreateRequest(segmentId), CancellationToken.None));

        Assert.Contains("finish_reason=length", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("completion_tokens=2048", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("max_tokens=2048", result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("private-response-marker", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0.001230006m, result.ActualCostUsd);
    }

    [Fact]
    public async Task StructuredPlanningExplicitlyDisablesThinkingWithExistingOutputBudget()
    {
        SegmentId segmentId = SegmentId.New();
        CapturingHandler handler = new(JsonResponse(segmentId));
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        Assert.IsType<ProviderPlanResult.Succeeded>(await provider.CreatePlanAsync(CreateRequest(segmentId), CancellationToken.None));

        using JsonDocument payload = JsonDocument.Parse(handler.Body);
        Assert.True(payload.RootElement.TryGetProperty("thinking", out JsonElement thinking));
        Assert.Equal("disabled", thinking.GetProperty("type").GetString());
        Assert.Equal(2048, payload.RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal("json_object", payload.RootElement.GetProperty("response_format").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("", "Assistant content is empty.")]
    [InlineData("{private-response-marker", "Structured plan JSON is invalid.")]
    [InlineData("{}", "Plan schema or required fields are invalid.")]
    public async Task PlanningDiagnosticsIdentifyRejectionStage(string content, string expected)
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId))!;
        response["choices"]![0]!["message"]!["content"] = content;
        using HttpClient client = new(new CapturingHandler(response.ToJsonString())) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        var result = Assert.IsType<ProviderPlanResult.InvalidResponse>(
            await provider.CreatePlanAsync(CreateRequest(segmentId), CancellationToken.None));

        Assert.EndsWith(expected, result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0.000002406m, result.ActualCostUsd);
        Assert.DoesNotContain("private-response-marker", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendsOnlySafeProfileConstraintsWithoutReferenceIdentity()
    {
        SegmentId segmentId = SegmentId.New();
        CapturingHandler handler = new(JsonResponse(segmentId));
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        DeepSeekEditPlanProvider provider = new(client, CreateOptions());
        EditingEvaluation evaluation = new(
        [
            new AudioDirectorDecision(
                "audio-director",
                "1.0.0",
                EditingDecisionStatus.Applied,
                [
                    new EditingDecisionReason(
                        "style.audio.loudness.applied",
                        "Style feature 'audio.loudness' was applied; value=-16, confidence=0.9, provenance=test@1.0.0."),
                    new EditingDecisionReason(
                        "style.audio.true-peak.skipped",
                        $"Ignored low-confidence value from {new string('a', 64)}.")
                ],
                -16m,
                -1m,
                6,
                6,
                false,
                null,
                null),
            new HookDecision(
                "hook-builder",
                "1.0.0",
                EditingDecisionStatus.Applied,
                [new EditingDecisionReason(
                    "style.hook.archetype.applied",
                    "Style feature 'hook.archetype' was applied; value=ResultFirst, confidence=0.9, provenance=test@1.0.0.")],
                [new HookCandidate(segmentId, "reference transcript must not leave the boundary", 0.9m)])
        ]);

        await provider.CreatePlanAsync(
            new ProviderPlanningRequest(
                null,
                EditTempo.Dynamic,
                null,
                false,
                [new ProviderSegment(segmentId, 2_000_000)],
                EditingEvaluation: evaluation),
            CancellationToken.None);

        using JsonDocument request = JsonDocument.Parse(handler.Body);
        string userContent = request.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        using JsonDocument userData = JsonDocument.Parse(userContent);
        JsonElement constraint = userData.RootElement
            .GetProperty("editingDecisions")[0]
            .GetProperty("profileConstraints")[0];
        Assert.Equal("style.audio.loudness.applied", constraint.GetProperty("code").GetString());
        Assert.Contains("provenance=test@1.0.0", constraint.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(new string('a', 64), userContent, StringComparison.Ordinal);
        Assert.DoesNotContain("style.audio.true-peak.skipped", userContent, StringComparison.Ordinal);
        Assert.DoesNotContain("reference transcript", userContent, StringComparison.Ordinal);
        Assert.Equal(segmentId.ToString(), userData.RootElement
            .GetProperty("editingDecisions")[1]
            .GetProperty("preferredSegmentIds")[0]
            .GetString());
        Assert.Equal(segmentId.ToString(), userData.RootElement.GetProperty("allowedSegments")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task MapsStructuredResponseAndSendsOnlyPlanningData()
    {
        SegmentId segmentId = SegmentId.New();
        CapturingHandler handler = new(JsonResponse(segmentId));
        using HttpClient client = new(handler)
        {
            BaseAddress = new Uri("https://api.deepseek.test/")
        };
        DeepSeekEditPlanProvider provider = new(
            client,
            new DeepSeekProviderOptions
            {
                ApiKey = "test-key",
                Model = "deepseek-flash",
                InputCacheHitPriceUsdPerMillionTokens = 0.003m,
                InputCacheMissPriceUsdPerMillionTokens = 0.15m,
                OutputPriceUsdPerMillionTokens = 0.6m
            });

        ProviderPlanResult result = await provider.CreatePlanAsync(
            new ProviderPlanningRequest(
                "Сделай динамично",
                EditTempo.Dynamic,
                2,
                true,
                [new ProviderSegment(segmentId, 2_000_000)],
                "Это расшифрованная речь.",
                0),
            CancellationToken.None);
        ProviderPlanResponse response = Assert.IsType<ProviderPlanResult.Succeeded>(result).Response;

        Assert.Equal(1, response.SchemaVersion);
        Assert.Equal(segmentId, Assert.Single(response.VideoClips).SegmentId);
        Assert.Equal(0.000002406m, response.ActualCostUsd);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("Bearer test-key", handler.Request.Headers.Authorization!.ToString());
        Assert.Contains("/chat/completions", handler.Request.RequestUri!.ToString());
        Assert.DoesNotContain("/var/", handler.Body, StringComparison.Ordinal);
        using JsonDocument request = JsonDocument.Parse(handler.Body);
        string systemContent = request.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString()!;
        Assert.Contains("\"output\":{\"startFrame\":0,\"endFrame\":30}", systemContent, StringComparison.Ordinal);
        string userContent = request.RootElement
            .GetProperty("messages")[1]
            .GetProperty("content")
            .GetString()!;
        using JsonDocument userData = JsonDocument.Parse(userContent);
        Assert.Equal("Сделай динамично", userData.RootElement.GetProperty("comment").GetString());
        Assert.Equal("Это расшифрованная речь.", userData.RootElement.GetProperty("extractedText").GetString());
        Assert.Equal(segmentId.ToString(), userData.RootElement
            .GetProperty("allowedSegments")[0]
            .GetProperty("id")
            .GetString());
        Assert.Equal(60, userData.RootElement
            .GetProperty("allowedSegments")[0]
            .GetProperty("durationFrames")
            .GetInt32());
        Assert.Contains("endFrame - startFrame must equal durationFrames", systemContent, StringComparison.Ordinal);
        Assert.Equal("json_object", request.RootElement
            .GetProperty("response_format")
            .GetProperty("type")
            .GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ConvertsHttpFailureToExpectedProviderDiagnosticWithoutLeakingKey(HttpStatusCode statusCode)
    {
        CapturingHandler handler = new("upstream diagnostic", statusCode, raw: true);
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        DeepSeekEditPlanProvider provider = new(client, new DeepSeekProviderOptions { ApiKey = "secret-key" });

        ProviderPlanResult result = await provider.CreatePlanAsync(
            new ProviderPlanningRequest(null, EditTempo.Dynamic, null, false, []),
            CancellationToken.None);
        ProviderPlanResult.TransientFailure failure =
            Assert.IsType<ProviderPlanResult.TransientFailure>(result);

        Assert.Equal(statusCode, failure.StatusCode);
        Assert.Contains(((int)statusCode).ToString(), failure.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-key", failure.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ConvertsNonRetryableHttpFailureToPermanentResult(HttpStatusCode statusCode)
    {
        CapturingHandler handler = new("request rejected", statusCode, raw: true);
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        DeepSeekEditPlanProvider provider = new(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            new ProviderPlanningRequest(null, EditTempo.Dynamic, null, false, []),
            CancellationToken.None);

        ProviderPlanResult.PermanentFailure failure =
            Assert.IsType<ProviderPlanResult.PermanentFailure>(result);
        Assert.Equal(statusCode, failure.StatusCode);
        Assert.Equal("planning.provider_failure", failure.ErrorCode);
    }

    [Fact]
    public async Task ConvertsStatuslessTransportFailureToTransientResult()
    {
        using HttpClient client = new(new ThrowingHandler(
            new HttpRequestException("connection reset")))
        {
            BaseAddress = new Uri("https://api.deepseek.test/")
        };
        DeepSeekEditPlanProvider provider = new(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            new ProviderPlanningRequest(null, EditTempo.Dynamic, null, false, []),
            CancellationToken.None);

        ProviderPlanResult.TransientFailure failure =
            Assert.IsType<ProviderPlanResult.TransientFailure>(result);
        Assert.Null(failure.StatusCode);
        Assert.Equal("connection reset", failure.ErrorMessage);
    }

    [Fact]
    public async Task ConvertsProviderTimeoutToTypedResult()
    {
        using HttpClient client = new(new ThrowingHandler(
            new TaskCanceledException("provider timeout")))
        {
            BaseAddress = new Uri("https://api.deepseek.test/")
        };
        DeepSeekEditPlanProvider provider = new(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            new ProviderPlanningRequest(null, EditTempo.Dynamic, null, false, []),
            CancellationToken.None);

        ProviderPlanResult.TimedOut timedOut = Assert.IsType<ProviderPlanResult.TimedOut>(result);
        Assert.Equal("planning.provider_timeout", timedOut.ErrorCode);
    }

    [Fact]
    public async Task CallerCancellationIsNotConvertedToTimeout()
    {
        CapturingHandler handler = new(JsonResponse(SegmentId.New()));
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        DeepSeekEditPlanProvider provider = new(client, CreateOptions());
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.CreatePlanAsync(
            new ProviderPlanningRequest(null, EditTempo.Dynamic, null, false, []),
            cancellation.Token));
    }

    [Fact]
    public async Task RejectsMalformedStructuredResponse()
    {
        CapturingHandler handler = new("{invalid", HttpStatusCode.OK, raw: true);
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        DeepSeekEditPlanProvider provider = new(client, new DeepSeekProviderOptions { ApiKey = "test-key" });

        ProviderPlanResult result = await provider.CreatePlanAsync(
            new ProviderPlanningRequest(null, EditTempo.Dynamic, null, false, []),
            CancellationToken.None);
        ProviderPlanResult.InvalidResponse invalid =
            Assert.IsType<ProviderPlanResult.InvalidResponse>(result);

        Assert.Contains("invalid JSON", invalid.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(invalid.ActualCostUsd);
    }

    [Fact]
    public async Task RecordedMalformedResponseIsRejectedBeforeMapping()
    {
        string response = await File.ReadAllTextAsync(Path.Combine(
            AppContext.BaseDirectory,
            "Planning",
            "Fixtures",
            "deepseek-malformed-response.v1.json"));
        CapturingHandler handler = new(response);
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(
            client,
            new DeepSeekProviderOptions
            {
                ApiKey = "test-key",
                InputCacheHitPriceUsdPerMillionTokens = 0.003m,
                InputCacheMissPriceUsdPerMillionTokens = 0.15m,
                OutputPriceUsdPerMillionTokens = 0.6m
            });

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ProviderPlanResult result = await provider.CreatePlanAsync(
                CreateRequest(new SegmentId(new Guid("11111111-1111-1111-1111-111111111111"))),
                CancellationToken.None);
            ProviderPlanResult.InvalidResponse invalid =
                Assert.IsType<ProviderPlanResult.InvalidResponse>(result);

            Assert.Equal("planning.provider_response_invalid", invalid.ErrorCode);
            Assert.StartsWith("DeepSeek returned an invalid structured planning response.", invalid.ErrorMessage, StringComparison.Ordinal);
            Assert.Equal(0.000002406m, invalid.ActualCostUsd);
        }
    }

    [Theory]
    [InlineData("choices-null", true)]
    [InlineData("choices-empty", true)]
    [InlineData("choice-null", true)]
    [InlineData("message-null", true)]
    [InlineData("role-invalid", true)]
    [InlineData("finish-reason-invalid", true)]
    [InlineData("content-empty", true)]
    [InlineData("usage-null", false)]
    [InlineData("prompt-tokens-missing", false)]
    [InlineData("completion-tokens-missing", false)]
    [InlineData("prompt-tokens-negative", false)]
    [InlineData("completion-tokens-negative", false)]
    [InlineData("cache-hit-tokens-negative", false)]
    [InlineData("cache-miss-tokens-negative", false)]
    [InlineData("cache-tokens-inconsistent", false)]
    [InlineData("total-tokens-inconsistent", false)]
    public async Task RejectsMalformedEnvelope(string scenario, bool hasKnownCost)
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId))!;
        ApplyEnvelopeMutation(response, scenario);
        CapturingHandler handler = new(response.ToJsonString());
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            CreateRequest(segmentId),
            CancellationToken.None);
        ProviderPlanResult.InvalidResponse invalid =
            Assert.IsType<ProviderPlanResult.InvalidResponse>(result);

        Assert.StartsWith("DeepSeek returned an invalid structured planning response.", invalid.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(hasKnownCost ? 0.000002406m : null, invalid.ActualCostUsd);
    }

    [Fact]
    public async Task AcceptsMissingOptionalCacheAndTotalTokenCounters()
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId))!;
        JsonObject usage = response["usage"]!.AsObject();
        usage.Remove("prompt_cache_hit_tokens");
        usage.Remove("prompt_cache_miss_tokens");
        usage.Remove("total_tokens");
        CapturingHandler handler = new(response.ToJsonString());
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            CreateRequest(segmentId),
            CancellationToken.None);
        ProviderPlanResponse planResponse = Assert.IsType<ProviderPlanResult.Succeeded>(result).Response;

        Assert.Equal(0.0000027m, planResponse.ActualCostUsd);
    }

    [Theory]
    [InlineData("prompt_cache_hit_tokens")]
    [InlineData("prompt_cache_miss_tokens")]
    public async Task DerivesMissingOptionalCacheCounterFromPromptTotal(string missingCounter)
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId))!;
        response["usage"]!.AsObject().Remove(missingCounter);
        CapturingHandler handler = new(response.ToJsonString());
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            CreateRequest(segmentId),
            CancellationToken.None);
        ProviderPlanResponse planResponse = Assert.IsType<ProviderPlanResult.Succeeded>(result).Response;

        Assert.Equal(0.000002406m, planResponse.ActualCostUsd);
    }

    [Theory]
    [InlineData("schema-version-missing")]
    [InlineData("schema-version-unsupported")]
    [InlineData("seed-missing")]
    [InlineData("video-clips-null")]
    [InlineData("video-clip-null")]
    [InlineData("segment-id-empty")]
    [InlineData("segment-id-invalid")]
    [InlineData("output-null")]
    [InlineData("start-frame-missing")]
    [InlineData("start-frame-negative")]
    [InlineData("end-frame-not-after-start")]
    [InlineData("crop-null")]
    [InlineData("crop-numeric")]
    [InlineData("captions-null")]
    [InlineData("caption-null")]
    [InlineData("caption-text-empty")]
    [InlineData("caption-output-null")]
    public async Task RejectsMalformedPlanBeforeMapping(string scenario)
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId, includeCaption: true))!;
        JsonNode plan = JsonNode.Parse(response["choices"]![0]!["message"]!["content"]!.GetValue<string>())!;
        ApplyPlanMutation(plan, scenario);
        response["choices"]![0]!["message"]!["content"] = plan.ToJsonString();
        CapturingHandler handler = new(response.ToJsonString());
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            CreateRequest(segmentId),
            CancellationToken.None);
        ProviderPlanResult.InvalidResponse invalid =
            Assert.IsType<ProviderPlanResult.InvalidResponse>(result);

        Assert.StartsWith("DeepSeek returned an invalid structured planning response.", invalid.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0.000002406m, invalid.ActualCostUsd);
    }

    [Theory]
    [InlineData("seed", 2_147_483_648L)]
    [InlineData("startFrame", 2_147_483_648L)]
    public async Task RejectsUnrepresentablePlanNumbersAsProviderError(string field, long value)
    {
        SegmentId segmentId = SegmentId.New();
        JsonNode response = JsonNode.Parse(JsonResponse(segmentId))!;
        JsonNode plan = JsonNode.Parse(response["choices"]![0]!["message"]!["content"]!.GetValue<string>())!;
        if (field == "seed")
        {
            plan["seed"] = value;
        }
        else
        {
            plan["videoClips"]![0]!["output"]![field] = value;
        }
        response["choices"]![0]!["message"]!["content"] = plan.ToJsonString();
        CapturingHandler handler = new(response.ToJsonString());
        using HttpClient client = new(handler) { BaseAddress = new Uri("https://api.deepseek.test/") };
        IEditPlanProvider provider = new DeepSeekEditPlanProvider(client, CreateOptions());

        ProviderPlanResult result = await provider.CreatePlanAsync(
            CreateRequest(segmentId),
            CancellationToken.None);
        ProviderPlanResult.InvalidResponse invalid =
            Assert.IsType<ProviderPlanResult.InvalidResponse>(result);

        Assert.StartsWith("DeepSeek returned an invalid structured planning response.", invalid.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0.000002406m, invalid.ActualCostUsd);
    }

    private static ProviderPlanningRequest CreateRequest(SegmentId segmentId) =>
        new(null, EditTempo.Dynamic, null, false, [new ProviderSegment(segmentId, 2_000_000)]);

    private static DeepSeekProviderOptions CreateOptions() => new()
    {
        ApiKey = "test-key",
        InputCacheHitPriceUsdPerMillionTokens = 0.003m,
        InputCacheMissPriceUsdPerMillionTokens = 0.15m,
        OutputPriceUsdPerMillionTokens = 0.6m
    };

    private static void ApplyEnvelopeMutation(JsonNode response, string scenario)
    {
        JsonObject root = response.AsObject();
        JsonObject usage = root["usage"]!.AsObject();
        JsonObject choice = root["choices"]![0]!.AsObject();
        JsonObject message = choice["message"]!.AsObject();
        switch (scenario)
        {
            case "choices-null": root["choices"] = null; break;
            case "choices-empty": root["choices"] = new JsonArray(); break;
            case "choice-null": root["choices"] = new JsonArray((JsonNode?)null); break;
            case "message-null": choice["message"] = null; break;
            case "role-invalid": message["role"] = "tool"; break;
            case "finish-reason-invalid": choice["finish_reason"] = "length"; break;
            case "content-empty": message["content"] = " "; break;
            case "usage-null": root["usage"] = null; break;
            case "prompt-tokens-missing": usage.Remove("prompt_tokens"); break;
            case "completion-tokens-missing": usage.Remove("completion_tokens"); break;
            case "prompt-tokens-negative": usage["prompt_tokens"] = -1; break;
            case "completion-tokens-negative": usage["completion_tokens"] = -1; break;
            case "cache-hit-tokens-negative": usage["prompt_cache_hit_tokens"] = -1; break;
            case "cache-miss-tokens-negative": usage["prompt_cache_miss_tokens"] = -1; break;
            case "cache-tokens-inconsistent": usage["prompt_cache_miss_tokens"] = 9; break;
            case "total-tokens-inconsistent": usage["total_tokens"] = 13; break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    private static void ApplyPlanMutation(JsonNode plan, string scenario)
    {
        JsonObject root = plan.AsObject();
        JsonObject clip = root["videoClips"]![0]!.AsObject();
        JsonObject output = clip["output"]!.AsObject();
        JsonObject caption = root["captions"]![0]!.AsObject();
        switch (scenario)
        {
            case "schema-version-missing": root.Remove("schemaVersion"); break;
            case "schema-version-unsupported": root["schemaVersion"] = 2; break;
            case "seed-missing": root.Remove("seed"); break;
            case "video-clips-null": root["videoClips"] = null; break;
            case "video-clip-null": root["videoClips"] = new JsonArray((JsonNode?)null); break;
            case "segment-id-empty": clip["segmentId"] = Guid.Empty.ToString(); break;
            case "segment-id-invalid": clip["segmentId"] = "not-a-guid"; break;
            case "output-null": clip["output"] = null; break;
            case "start-frame-missing": output.Remove("startFrame"); break;
            case "start-frame-negative": output["startFrame"] = -1; break;
            case "end-frame-not-after-start": output["endFrame"] = 0; break;
            case "crop-null": clip["crop"] = null; break;
            case "crop-numeric": clip["crop"] = "0"; break;
            case "captions-null": root["captions"] = null; break;
            case "caption-null": root["captions"] = new JsonArray((JsonNode?)null); break;
            case "caption-text-empty": caption["text"] = " "; break;
            case "caption-output-null": caption["output"] = null; break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    private static string JsonResponse(SegmentId segmentId, bool includeCaption = false) => JsonSerializer.Serialize(new
    {
        id = "test-completion",
        model = "deepseek-flash",
        choices = new[]
        {
            new
            {
                index = 0,
                finish_reason = "stop",
                message = new
                {
                    role = "assistant",
                    content = JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1,
                        seed = 7,
                        videoClips = new[]
                        {
                            new
                            {
                                segmentId = segmentId.ToString(),
                                output = new { startFrame = 0, endFrame = 60 },
                                crop = "Fit"
                            }
                        },
                        captions = includeCaption
                            ? new[] { new { text = "Caption", output = new { startFrame = 0, endFrame = 30 } } }
                            : Array.Empty<object>()
                    })
                }
            }
        },
        usage = new
        {
            prompt_tokens = 10,
            completion_tokens = 2,
            total_tokens = 12,
            prompt_cache_hit_tokens = 2,
            prompt_cache_miss_tokens = 8
        }
    });

    private sealed class CapturingHandler(
        string response,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        bool raw = false) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                StatusCode = statusCode,
                Content = raw
                    ? new StringContent(response)
                    : JsonContent.Create(JsonDocument.Parse(response).RootElement)
            };
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
