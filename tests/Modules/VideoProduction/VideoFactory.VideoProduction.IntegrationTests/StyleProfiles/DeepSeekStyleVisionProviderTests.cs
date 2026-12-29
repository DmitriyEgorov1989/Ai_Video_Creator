using System.Net;
using System.Net.Http.Json;
using System.Collections.Immutable;
using System.Text.Json;
using System.Security.Cryptography;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Infrastructure.Planning;
using VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

namespace VideoFactory.VideoProduction.IntegrationTests.StyleProfiles;

public sealed class DeepSeekStyleVisionProviderTests
{
    [Fact]
    public async Task AcceptsVerifiedDetailedFramesForCaptionAppearance()
    {
        byte[] bytes = [.. ThumbnailJpegBytes];
        bytes[7] = 5; bytes[8] = 0;
        bytes[9] = 2; bytes[10] = 208;
        var frame = CreateFrame() with { JpegBytes = bytes, WidthPixels = 720, HeightPixels = 1280,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
        using HttpClient client = CreateClient(new CapturingHandler(SuccessResponse()));

        var result = await new DeepSeekStyleVisionProvider(client, CreateOptions()).AnalyzeAsync(
            CreateRequest() with { Frames = [frame] }, CancellationToken.None);

        Assert.IsType<StyleVisionResult.Succeeded>(result);
    }

    [Fact]
    public async Task CostEstimateReservesPublishedMaximumImageTokensWithoutHttp()
    {
        CountingHandler handler = new();
        using HttpClient client = CreateClient(handler);
        var provider = new DeepSeekStyleVisionProvider(client, new DeepSeekProviderOptions
            { ApiKey = "test-key", InputCacheMissPriceUsdPerMillionTokens = 1m, MaxOutputTokens = 1 });
        var request = CreateRequest() with { Frames = Enumerable.Range(0, 8).Select(_ => CreateFrame()).ToImmutableArray() };

        var result = await provider.EstimateCostAsync(request, CancellationToken.None);

        Assert.True(result.EstimatedCostUsd >= 0.008192m, "Eight images require a reserve of 8192 image tokens at the configured rate.");
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task MapsBoundedCaptionAppearanceAndMarksVisualFontMatchAsApproximate()
    {
        CaptionAppearance appearance = new(new CaptionRecipe(0.1m, 0.65m, 0.8m, 0.15m, 0.04m,
            CaptionWeight.Bold, "#FFFFFF", "#000000", 0m, CaptionBorder.Outline, CaptionCasing.Uppercase,
            CaptionAnimationKind.WordByWord, 1), CaptionFontPreset.Montserrat, CaptionHighlightKind.ActiveWord, "#FFFF00", 0.001m, 0.9m, false,
            italic: true, placements: [new(0m, 0.2m, 0.1m, 0.1m, 0.8m, 0.2m), new(0.2m, 1m, 0.1m, 0.7m, 0.8m, 0.2m)],
            ownerApproval: new CaptionOwnerApproval(new string('a', 64), DateTimeOffset.Parse("2026-12-24T12:00:00Z")));
        Dictionary<string, object> document = ValidDocument();
        document["captionAppearance"] = JsonSerializer.SerializeToElement(appearance, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        CapturingHandler handler = new(Envelope(JsonSerializer.Serialize(document), null));
        using HttpClient client = CreateClient(handler);

        var result = Assert.IsType<StyleVisionResult.Succeeded>(await new DeepSeekStyleVisionProvider(client, CreateOptions())
            .AnalyzeAsync(CreateRequest(), CancellationToken.None));

        Assert.Equal(CaptionFontPreset.Montserrat, result.Analysis.CaptionAppearance!.FontPreset);
        Assert.Equal(0.04m, result.Analysis.CaptionAppearance.Recipe.FontSizeHeightFraction);
        Assert.True(result.Analysis.CaptionAppearance.FontIsApproximate);
        Assert.Null(result.Analysis.CaptionAppearance.OwnerApproval);
        Assert.True(result.Analysis.CaptionAppearance.Italic);
        Assert.Equal(2, result.Analysis.CaptionAppearance.Placements.Length);
        using JsonDocument payload = JsonDocument.Parse(handler.Body);
        Assert.Contains("captionAppearance", payload.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    private static readonly byte[] ThumbnailJpegBytes =
    [
        0xff, 0xd8,
        0xff, 0xc0, 0x00, 0x0b, 0x08, 0x00, 0xb4, 0x01, 0x40, 0x01, 0x01, 0x11, 0x00,
        0xff, 0xd9
    ];

    [Fact]
    public async Task TokenLimitFailurePreservesUsageAndReportsSafeSpecificReason()
    {
        using HttpClient client = CreateClient(new StubHandler(new
        {
            choices = new[] { new { finish_reason = "length", message = new
                { role = "assistant", content = "private-response-marker", reasoning_content = "private-reasoning-marker" } } },
            usage = new { prompt_tokens = 10, completion_tokens = 512, total_tokens = 522,
                prompt_cache_hit_tokens = 2, prompt_cache_miss_tokens = 8 }
        }));
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        var malformed = Assert.IsType<StyleVisionResult.MalformedResponse>(result);
        Assert.Equal("style_vision.provider_response_malformed", malformed.ErrorCode);
        Assert.Contains("finish_reason=length", malformed.Diagnostic, StringComparison.Ordinal);
        Assert.Equal(512, malformed.Usage!.CompletionTokens);
        Assert.Equal(0.000308406m, malformed.Usage.ActualCostUsd);
        Assert.DoesNotContain("private-", malformed.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReturnsMalformedResponseWithKnownUsageForInvalidStructuredContent()
    {
        using HttpClient client = new(new StubHandler(new
        {
            choices = new[]
            {
                new
                {
                    finish_reason = "stop",
                    message = new { role = "assistant", content = "{invalid" }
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
        }))
        {
            BaseAddress = new Uri("https://api.deepseek.test/")
        };
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(
            new StyleVisionRequest(
                new string('a', 64),
                ImmutableArray.Create(CreateFrame()),
                null),
            CancellationToken.None);
        StyleVisionResult.MalformedResponse malformed =
            Assert.IsType<StyleVisionResult.MalformedResponse>(result);

        Assert.Equal(10, malformed.Usage!.PromptTokens);
        Assert.Equal(2, malformed.Usage.PromptCacheHitTokens);
        Assert.Equal(8, malformed.Usage.PromptCacheMissTokens);
        Assert.Equal(2, malformed.Usage.CompletionTokens);
        Assert.Equal(0.000002406m, malformed.Usage.ActualCostUsd);
    }

    [Fact]
    public async Task MapsStructuredResponseAndSendsDataOnlyMultimodalPayload()
    {
        CapturingHandler handler = new(SuccessResponse());
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);
        StyleVisionResult.Succeeded succeeded = Assert.IsType<StyleVisionResult.Succeeded>(result);

        Assert.Equal("LowerThird", succeeded.Analysis.Captions.Value);
        Assert.Equal("Warm", succeeded.Analysis.Palette.Value);
        Assert.Equal("Cut", succeeded.Analysis.Transition.Value);
        Assert.Equal("ProductReveal", succeeded.Analysis.VisualHook.Value);
        using JsonDocument payload = JsonDocument.Parse(handler.Body);
        Assert.Equal("json_object", payload.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        JsonElement content = payload.RootElement.GetProperty("messages")[1].GetProperty("content");
        string userData = content[0].GetProperty("text").GetString()!;
        using JsonDocument data = JsonDocument.Parse(userData);
        Assert.Equal(new string('a', 64), data.RootElement.GetProperty("referenceSha256").GetString());
        Assert.Equal("Balanced", data.RootElement.GetProperty("localAnalysis").GetProperty("exposure").GetProperty("value").GetString());
        Assert.DoesNotContain("C:\\", userData, StringComparison.Ordinal);
        Assert.Equal(
            $"data:image/jpeg;base64,{Convert.ToBase64String(ThumbnailJpegBytes)}",
            content[1].GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task StructuredTypeFailureReportsKnownPathWithoutResponseValues()
    {
        using HttpClient client = CreateClient(new StubHandler(Envelope(
            """{"captionLayout":{"value":"LowerThird","confidence":"private-response-marker"}}""", null)));
        var result = Assert.IsType<StyleVisionResult.MalformedResponse>(await new DeepSeekStyleVisionProvider(client, CreateOptions())
            .AnalyzeAsync(CreateRequest(), CancellationToken.None));
        Assert.Contains("kind=structure", result.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("path=$.captionLayout.confidence", result.Diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("private-response-marker", result.Diagnostic, StringComparison.Ordinal);
        Assert.NotNull(result.Usage);
    }

    [Fact]
    public async Task UnexpectedPropertyDiagnosticDoesNotExposeItsNameOrValue()
    {
        using HttpClient client = CreateClient(new StubHandler(Envelope(
            """{"private-field-marker":"private-value-marker"}""", null)));
        var result = Assert.IsType<StyleVisionResult.MalformedResponse>(await new DeepSeekStyleVisionProvider(client, CreateOptions())
            .AnalyzeAsync(CreateRequest(), CancellationToken.None));
        Assert.Contains("kind=structure", result.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("unknownFields=1", result.Diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain("private-", result.Diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "Assistant content is empty.")]
    [InlineData("{private-response-marker", "Structured JSON is invalid.")]
    [InlineData("{}", "Structured categories are invalid.")]
    public async Task MalformedDiagnosticsIdentifyStageWithoutIncludingResponse(string content, string expected)
    {
        using HttpClient client = CreateClient(new StubHandler(Envelope(content, refusal: null)));
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        var result = Assert.IsType<StyleVisionResult.MalformedResponse>(
            await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None));

        Assert.EndsWith(expected, result.Diagnostic, StringComparison.Ordinal);
        Assert.NotNull(result.Usage);
        Assert.DoesNotContain("private-response-marker", result.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShortClassificationExplicitlyDisablesThinkingWithoutIncreasingTokenBudget()
    {
        CapturingHandler handler = new(SuccessResponse());
        using HttpClient client = CreateClient(handler);
        DeepSeekProviderOptions options = CreateOptions();
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, options);

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        Assert.IsType<StyleVisionResult.Succeeded>(result);
        using JsonDocument payload = JsonDocument.Parse(handler.Body);
        Assert.True(payload.RootElement.TryGetProperty("thinking", out JsonElement thinking));
        Assert.Equal("disabled", thinking.GetProperty("type").GetString());
        Assert.Equal(options.MaxOutputTokens, payload.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task ReturnsRefusedWithKnownUsage()
    {
        CapturingHandler handler = new(Envelope(content: null, refusal: "request refused"));
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);
        StyleVisionResult.Refused refused = Assert.IsType<StyleVisionResult.Refused>(result);

        Assert.Equal("DeepSeek refused the style vision request.", refused.Diagnostic);
        Assert.NotNull(refused.Usage);
    }

    [Fact]
    public async Task ReturnsRefusedWhenProviderOmitsUsage()
    {
        CapturingHandler handler = new(new
        {
            choices = new[]
            {
                new
                {
                    finish_reason = "stop",
                    message = new { role = "assistant", content = (string?)null, refusal = "request refused" }
                }
            }
        });
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        StyleVisionResult.Refused refused = Assert.IsType<StyleVisionResult.Refused>(result);
        Assert.Null(refused.Usage);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task MapsHttpFailureWithoutLeakingToken(HttpStatusCode statusCode, bool transient)
    {
        CapturingHandler handler = new("provider-body-marker test-key", statusCode, raw: true);
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        if (transient)
            Assert.IsType<StyleVisionResult.TransientFailure>(result);
        else
            Assert.IsType<StyleVisionResult.PermanentFailure>(result);
        Assert.DoesNotContain("test-key", result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("provider-body-marker", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConvertsProviderCancellationToTimedOut()
    {
        using HttpClient client = CreateClient(new ThrowingHandler(new TaskCanceledException("timeout")));
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        Assert.IsType<StyleVisionResult.TimedOut>(result);
    }

    [Fact]
    public async Task PropagatesCallerCancellation()
    {
        using HttpClient client = CreateClient(new ThrowingHandler(new TaskCanceledException("cancelled")));
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.AnalyzeAsync(CreateRequest(), cancellation.Token));
    }

    [Fact]
    public async Task PreservesValidatedLowConfidenceCategoryForApplicationMapping()
    {
        CapturingHandler handler = new(SuccessResponse(captionConfidence: 0.49m));
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);
        StyleVisionResult.Succeeded succeeded = Assert.IsType<StyleVisionResult.Succeeded>(result);

        Assert.Equal("LowerThird", succeeded.Analysis.Captions.Value);
        Assert.Equal(0.49m, succeeded.Analysis.Captions.ConfidenceFraction);
    }

    [Fact]
    public async Task EstimatesTextImagesAndMaximumOutputWithoutHttp()
    {
        CountingHandler handler = new();
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionCostEstimate estimate = await provider.EstimateCostAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal("deepseek", estimate.Provider);
        Assert.Equal("deepseek-flash", estimate.Model);
        Assert.True(estimate.EstimatedCostUsd > 0m);
        Assert.Equal(0, handler.CallCount);
    }

    [Theory]
    [InlineData("captionLayout")]
    [InlineData("palette")]
    [InlineData("transition")]
    [InlineData("visualHook")]
    public async Task RejectsUnknownClosedCategoryBeforeDomainMapping(string field)
    {
        Dictionary<string, object> document = ValidDocument();
        document[field] = new { value = "Invented", confidence = 0.9m };
        CapturingHandler handler = new(Envelope(JsonSerializer.Serialize(document), refusal: null));
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        Assert.IsType<StyleVisionResult.MalformedResponse>(result);
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("1.01")]
    public async Task RejectsConfidenceOutsideUnitInterval(string confidenceText)
    {
        decimal confidence = decimal.Parse(confidenceText, System.Globalization.CultureInfo.InvariantCulture);
        Dictionary<string, object> document = ValidDocument();
        document["captionLayout"] = new { value = "LowerThird", confidence };
        CapturingHandler handler = new(Envelope(JsonSerializer.Serialize(document), refusal: null));
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        Assert.IsType<StyleVisionResult.MalformedResponse>(result);
    }

    [Fact]
    public async Task RejectsUnknownStructuredResponseField()
    {
        Dictionary<string, object> document = ValidDocument();
        document["unexpected"] = true;
        CapturingHandler handler = new(Envelope(JsonSerializer.Serialize(document), refusal: null));
        using HttpClient client = CreateClient(handler);
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());

        StyleVisionResult result = await provider.AnalyzeAsync(CreateRequest(), CancellationToken.None);

        Assert.IsType<StyleVisionResult.MalformedResponse>(result);
    }

    [Fact]
    public async Task RejectsFrameThatIsNotAVerifiedThumbnail()
    {
        using HttpClient client = CreateClient(new CapturingHandler(SuccessResponse()));
        IStyleVisionProvider provider = new DeepSeekStyleVisionProvider(client, CreateOptions());
        StyleVisionRequest request = CreateRequest() with
        {
            Frames = ImmutableArray.Create(CreateFrame(widthPixels: 319))
        };

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.AnalyzeAsync(request, CancellationToken.None));
    }

    private static DeepSeekProviderOptions CreateOptions() => new()
    {
        ApiKey = "test-key",
        InputCacheHitPriceUsdPerMillionTokens = 0.003m,
        InputCacheMissPriceUsdPerMillionTokens = 0.15m,
        OutputPriceUsdPerMillionTokens = 0.6m
    };

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        BaseAddress = new Uri("https://api.deepseek.test/")
    };

    private static StyleVisionRequest CreateRequest() => new(
        new string('a', 64),
        ImmutableArray.Create(CreateFrame()),
        new StyleReferenceCvAnalysis(
            new StyleCategory<ExposureStyle>(ExposureStyle.Balanced, 0.8m),
            new StyleCategory<PaletteStyle>(PaletteStyle.Warm, 0.7m),
            new StyleCategory<CaptionLayout>(CaptionLayout.LowerThird, 0.9m),
            new StyleCategory<TransitionKind>(TransitionKind.Cut, 1m),
            "cv-v1"));

    private static StyleVisionFrame CreateFrame(int widthPixels = 320)
    {
        byte[] bytes = ThumbnailJpegBytes;
        return new StyleVisionFrame(
            bytes,
            1_000_000,
            widthPixels,
            180,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            StyleReferenceFramePurpose.Opening);
    }

    private static object SuccessResponse(decimal captionConfidence = 0.9m)
    {
        Dictionary<string, object> document = ValidDocument();
        document["captionLayout"] = new { value = "LowerThird", confidence = captionConfidence };
        return Envelope(JsonSerializer.Serialize(document), refusal: null);
    }

    private static Dictionary<string, object> ValidDocument() => new()
    {
        ["captionLayout"] = new { value = "LowerThird", confidence = 0.9m },
        ["palette"] = new { value = "Warm", confidence = 0.8m },
        ["transition"] = new { value = "Cut", confidence = 0.95m },
        ["visualHook"] = new { value = "ProductReveal", confidence = 0.75m }
    };

    private static object Envelope(string? content, string? refusal) => new
    {
        choices = new[]
        {
            new
            {
                finish_reason = "stop",
                message = new { role = "assistant", content, refusal }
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
    };

    private sealed class StubHandler(object response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage
            {
                Content = JsonContent.Create(response)
            });
    }

    private sealed class CapturingHandler(
        object response,
        HttpStatusCode statusCode = HttpStatusCode.OK,
        bool raw = false) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode)
            {
                Content = raw
                    ? new StringContent((string)response)
                    : JsonContent.Create(response)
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

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
