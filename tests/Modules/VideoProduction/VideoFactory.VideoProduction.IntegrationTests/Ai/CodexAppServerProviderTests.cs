using System.Security.Cryptography;
using System.Text.Json;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;
using VideoFactory.VideoProduction.Infrastructure.Storage;
using VideoFactory.VideoProduction.IntegrationTests.Storage;

namespace VideoFactory.VideoProduction.IntegrationTests.Ai;

public sealed class CodexAppServerProviderTests
{
    [Fact]
    public async Task UpstreamDiagnosticKeepsKnownCodeParameterAndRequestIdButNotRawBody()
    {
        var session = Conversation(JsonSerializer.Serialize(new
        {
            method = "turn/completed", @params = new
            {
                threadId = "thread-1", turn = new
                {
                    id = "turn-1", status = "failed", error = new
                    {
                        message = "upstream response: {\"error\":{\"code\":\"subscription_sharing_unsupported_capability\",\"param\":\"tools[0].type\",\"message\":\"Bearer synthetic-sensitive-token\"}} request id: req_test123",
                        codexErrorInfo = new { httpConnectionFailed = new { httpStatusCode = 400 } }
                    }
                }
            }
        }));
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Contains("subscription_sharing_unsupported_capability", reply.Failure!.Message, StringComparison.Ordinal);
        Assert.Contains("tools[0].type", reply.Failure.Message, StringComparison.Ordinal);
        Assert.Contains("req_test123", reply.Failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-sensitive-token", JsonSerializer.Serialize(reply), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("httpConnectionFailed", 400, AiFailureKind.Permanent)]
    [InlineData("httpConnectionFailed", 401, AiFailureKind.AuthenticationRequired)]
    [InlineData("httpConnectionFailed", 403, AiFailureKind.Permanent)]
    [InlineData("httpConnectionFailed", 429, AiFailureKind.QuotaExceeded)]
    [InlineData("httpConnectionFailed", 503, AiFailureKind.UnknownOutcome)]
    [InlineData("responseStreamDisconnected", 400, AiFailureKind.UnknownOutcome)]
    public async Task StructuredUpstreamErrorPreservesVariantAndStatusWithoutSensitiveText(string variant, int status, AiFailureKind expected)
    {
        var session = Conversation(JsonSerializer.Serialize(new
        {
            method = "turn/completed", @params = new
            {
                threadId = "thread-1", turn = new
                {
                    id = "turn-1", status = "failed", error = new
                    {
                        message = "Synthetic private input and Bearer synthetic-sensitive-token",
                        codexErrorInfo = new Dictionary<string, object> { [variant] = new { httpStatusCode = status } }
                    }
                }
            }
        }));
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Equal(expected, reply.Failure?.Kind);
        Assert.Equal($"codex.{variant}.{status}", reply.Failure?.Code);
        Assert.DoesNotContain("synthetic-sensitive-token", JsonSerializer.Serialize(reply), StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic private input", JsonSerializer.Serialize(reply), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutorRejectsSemanticallyInvalidJsonAndDoesNotRepeatProviderCall()
    {
        await using var database = await TemporarySqliteDatabase.CreateAsync();
        var session = Conversation(
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"type":"agentMessage","phase":"final_answer","text":"{\"unexpected\":true}"}}}""",
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""");
        var factory = new FakeFactory(session);
        var provider = new CodexAppServerProvider(factory);
        var executor = new AiCallExecutor([provider], new SqliteAiOperationStore(database.ConnectionString));
        var route = new AiRoute(new("codex", "test-model"));
        static bool Validate(string json)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
                && document.RootElement.EnumerateObject().Count() == 1;
        }
        var first = await executor.ExecuteAsync(Request(), route, Validate, CancellationToken.None);
        var second = await executor.ExecuteAsync(Request(), route, Validate, CancellationToken.None);
        Assert.Equal(AiFailureKind.InvalidResponse, first.Failure?.Kind);
        Assert.Equal(first.Failure, second.Failure);
        Assert.Equal(1, factory.Calls);
    }

    [Fact]
    public async Task RpcErrorKeepsOriginalNumericCodeWithoutReturningRawDiagnostic()
    {
        var session = new FakeSession("""{"id":1,"error":{"code":-32602,"message":"Synthetic private diagnostic."}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Equal(AiFailureKind.Permanent, reply.Failure?.Kind);
        Assert.Equal("codex.rpc.-32602", reply.Failure?.Code);
        Assert.DoesNotContain("Synthetic private diagnostic", reply.Failure!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalTextWithoutTurnCompletionIsNotSuccess()
    {
        var session = Conversation("""{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"type":"agentMessage","phase":"final_answer","text":"{}"}}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Equal(AiFailureKind.UnknownOutcome, reply.Failure?.Kind);
        Assert.Null(reply.Json);
    }

    [Fact]
    public async Task CompletionEventsMayArriveBeforeTurnStartResponse()
    {
        var session = new FakeSession(
            """{"id":1,"result":{}}""",
            """{"id":2,"result":{"thread":{"id":"thread-1"}}}""",
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"type":"agentMessage","phase":"final_answer","text":"{}"}}}""",
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""",
            """{"id":3,"result":{"turn":{"id":"turn-1"}}}""");
        Assert.True((await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task ServerApprovalRequestIsNeverGranted()
    {
        var session = Conversation("""{"id":50,"method":"item/commandExecution/requestApproval","params":{"threadId":"thread-1","turnId":"turn-1"}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Equal("codex.server_request_not_allowed", reply.Failure?.Code);
        Assert.Equal(4, session.Sent.Count);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task MissingAuthenticationReturnsTypedWait()
    {
        var reply = await new CodexAppServerProvider(new FakeFactory(null)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Equal(AiFailureKind.AuthenticationRequired, reply.Failure?.Kind);
    }

    [Fact]
    public async Task ForeignTurnMessagesDoNotReplaceCurrentAnswer()
    {
        var session = Conversation(
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"type":"agentMessage","phase":"final_answer","text":"{\"ok\":true}"}}}""",
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"foreign-turn","item":{"type":"agentMessage","phase":"final_answer","text":"{\"ok\":false}"}}}""",
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.True(reply.IsSuccess);
        Assert.Equal("{\"ok\":true}", reply.Json);
    }

    [Fact]
    public async Task KeepsMeasuredTokenUsageWithoutInventingSubscriptionPrice()
    {
        var session = Conversation(
            """{"method":"thread/tokenUsage/updated","params":{"threadId":"thread-1","turnId":"turn-1","tokenUsage":{"total":{"inputTokens":21,"outputTokens":8},"last":{"inputTokens":21,"outputTokens":8}}}}""",
            """{"method":"thread/tokenUsage/updated","params":{"threadId":"foreign-thread","turnId":"turn-1","tokenUsage":{"total":{"inputTokens":999,"outputTokens":999}}}}""",
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"type":"agentMessage","phase":"final_answer","text":"{}"}}}""",
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.True(reply.IsSuccess);
        Assert.Equal(new AiUsage(AiBillingKind.ChatGptPlan, 21, 8, null), reply.Usage);
    }

    [Theory]
    [InlineData("item/started")]
    [InlineData("item/completed")]
    public async Task ToolActivityPreventsAcceptingAnOtherwiseValidAnswer(string method)
    {
        var session = Conversation(
            JsonSerializer.Serialize(new { method, @params = new { threadId = "thread-1", turnId = "turn-1", item = new { type = "commandExecution" } } }),
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"type":"agentMessage","phase":"final_answer","text":"{}"}}}""",
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.False(reply.IsSuccess);
        Assert.Equal("codex.tool_activity_not_allowed", reply.Failure?.Code);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task ImageHashMismatchIsRejectedBeforeOpeningSession()
    {
        var factory = new FakeFactory(null);
        var request = Request();
        request = request with { Images = [request.Images[0] with { Sha256 = new string('0', 64) }] };
        var reply = await new CodexAppServerProvider(factory).ExecuteAsync(request, "test-model", CancellationToken.None);
        Assert.Equal(AiFailureKind.Permanent, reply.Failure?.Kind);
        Assert.Equal(0, factory.Calls);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"ok\":true,\"ok\":false}")]
    public async Task RejectsMalformedOrAmbiguousFinalJson(string answer)
    {
        var session = Conversation(JsonSerializer.Serialize(new { method = "item/completed", @params = new
        { threadId = "thread-1", turnId = "turn-1", item = new { type = "agentMessage", text = answer, phase = "final_answer" } } }),
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""");
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.Equal(AiFailureKind.InvalidResponse, reply.Failure?.Kind);
    }

    [Theory]
    [InlineData("unauthorized", AiFailureKind.AuthenticationRequired)]
    [InlineData("usageLimitExceeded", AiFailureKind.QuotaExceeded)]
    [InlineData("badRequest", AiFailureKind.Permanent)]
    public async Task MapsConfirmedProviderFailuresWithoutRetry(string error, AiFailureKind expected)
    {
        var session = Conversation("""{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"failed","error":{"message":"Synthetic failure.","codexErrorInfo":"ERROR"}}}}""".Replace("ERROR", error, StringComparison.Ordinal));
        var reply = await new CodexAppServerProvider(new FakeFactory(session)).ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.False(reply.IsSuccess);
        Assert.Equal(expected, reply.Failure?.Kind);
        Assert.Equal(error, reply.Failure?.Code);
        Assert.True(session.Disposed);
    }

    private static FakeSession Conversation(params string[] events) => new(
        ["""{"id":1,"result":{"userAgent":"codex/0.180.0"}}""",
         """{"id":2,"result":{"thread":{"id":"thread-1"}}}""",
         """{"id":3,"result":{"turn":{"id":"turn-1","status":"inProgress"}}}""", .. events]);

    [Fact]
    public async Task SendsImagesAndSchemaAndAcceptsOnlyCompletedTurn()
    {
        var session = new FakeSession(
            """{"id":1,"result":{"userAgent":"codex/0.180.0"}}""",
            """{"id":2,"result":{"thread":{"id":"thread-1"}}}""",
            """{"id":3,"result":{"turn":{"id":"turn-1","status":"inProgress"}}}""",
            """{"method":"item/completed","params":{"threadId":"thread-1","turnId":"turn-1","item":{"id":"answer","type":"agentMessage","phase":"final_answer","text":"{\"ok\":true}"}}}""",
            """{"method":"turn/completed","params":{"threadId":"thread-1","turn":{"id":"turn-1","status":"completed"}}}""");
        IAiProvider provider = new CodexAppServerProvider(new FakeFactory(session));
        var reply = await provider.ExecuteAsync(Request(), "test-model", CancellationToken.None);
        Assert.True(reply.IsSuccess);
        Assert.Equal("{\"ok\":true}", reply.Json);
        Assert.Null(reply.Usage?.ActualCostUsd);
        Assert.True(session.Disposed);
        Assert.Equal(new[] { "initialize", "initialized", "thread/start", "turn/start" },
            session.Sent.Select(json => JsonDocument.Parse(json).RootElement.GetProperty("method").GetString()));
        using var thread = JsonDocument.Parse(session.Sent[2]);
        Assert.Equal("Return JSON only.", thread.RootElement.GetProperty("params").GetProperty("baseInstructions").GetString());
        using var turn = JsonDocument.Parse(session.Sent[3]);
        var parameters = turn.RootElement.GetProperty("params");
        Assert.False(thread.RootElement.GetProperty("params").TryGetProperty("sandbox", out _));
        Assert.False(parameters.TryGetProperty("sandboxPolicy", out _));
        Assert.Equal("object", parameters.GetProperty("outputSchema").GetProperty("type").GetString());
        Assert.Equal("synthetic input", parameters.GetProperty("input")[0].GetProperty("text").GetString());
        Assert.Equal("localImage", parameters.GetProperty("input")[1].GetProperty("type").GetString());
        Assert.Equal(session.ImagePaths[1], parameters.GetProperty("input")[2].GetProperty("path").GetString());
    }

    private static AiRequest Request()
    {
        byte[] image = [0xff, 0xd8, 0xff, 0xe0, 0xff, 0xd9];
        var hash = Convert.ToHexStringLower(SHA256.HashData(image));
        return new("test", "Return JSON only.", "synthetic input",
            """{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"],"additionalProperties":false}""",
            [new("frame-1", image, hash), new("frame-2", image, hash)], 128, 0);
    }

    private sealed class FakeFactory(FakeSession? session) : ICodexSessionFactory
    {
        public int Calls { get; private set; }
        public Task<ICodexSession?> OpenAsync(AiRequest request, CancellationToken cancellationToken)
        { Calls++; return Task.FromResult<ICodexSession?>(session); }
    }

    private sealed class FakeSession(params string[] incoming) : ICodexSession
    {
        private readonly Queue<string> messages = new(incoming);
        public string WorkingDirectory => Path.GetTempPath();
        public IReadOnlyList<string> ImagePaths => [Path.Combine(WorkingDirectory, "frame-0.jpg"), Path.Combine(WorkingDirectory, "frame-1.jpg")];
        public List<string> Sent { get; } = [];
        public bool Disposed { get; private set; }
        public Task SendAsync(string json, CancellationToken cancellationToken) { Sent.Add(json); return Task.CompletedTask; }
        public Task<string?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(messages.TryDequeue(out var message) ? message : null);
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
}
