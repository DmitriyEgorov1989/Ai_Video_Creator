using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VideoFactory.VideoProduction.IntegrationTests.Ai;

public sealed class ChatGptAuthorizationTests
{
    [Fact]
    public async Task VerifiedRegistrationWithoutPlanScopeIsReusedWithoutActivatingTokens()
    {
        using var fixture = new Fixture();
        var (start, query) = await fixture.Begin();
        fixture.Server.InvalidClaim = "scope";
        Assert.Equal("oauth.scope_missing", (await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None)).ErrorCode);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        var (_, next) = await fixture.Begin();
        Assert.Equal("oaiapp_synthetic", next["client_id"]);
        Assert.False(next.ContainsKey("agent_name_hint"));
    }

    [Fact]
    public async Task RejectedAccountAndSupersededAttemptCannotAuthorizeRecovery()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        string key = new('c', 64);
        fixture.Operations.Wait(key, 1);
        Assert.True(await fixture.Auth.TrackWaitAsync(new(key, 1), CancellationToken.None));
        var (start, query) = await fixture.Begin();
        fixture.Server.Subject = "other-owner";
        Assert.Equal("oauth.subject_invalid", (await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}", CancellationToken.None)).ErrorCode);
        Assert.Empty(fixture.Operations.Confirmed);
        fixture.Server.Subject = "synthetic-owner";
        fixture.Operations.Wait(key, 2);
        await fixture.Login();
        Assert.Empty(fixture.Operations.Confirmed);
        Assert.True(await fixture.Auth.TrackWaitAsync(new(key, 2), CancellationToken.None));
        await fixture.Login();
        Assert.Equal([new AiOperationReference(key, 2)], fixture.Operations.Confirmed);
    }

    [Fact]
    public async Task TemporaryRefreshFailureIsNotReportedAsMissingAuthenticationByProvider()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        fixture.Server.RefreshError = "temporarily_unavailable";
        fixture.Server.RefreshStatus = HttpStatusCode.ServiceUnavailable;
        fixture.Clock.Advance(TimeSpan.FromMinutes(61));
        var factory = new CodexProcessSessionFactory(Path.Combine(fixture.Root, "missing-codex"), new string('0', 64), fixture.Root,
            fixture.Auth.GetAccessTokenAsync);
        var provider = new CodexAppServerProvider(factory, authorization: fixture.Auth);
        var result = await provider.ExecuteAsync(new AiRequest("test", "Return JSON", "test", "{}", [], 128, 0), "test-model", CancellationToken.None);
        Assert.Equal(AiFailureKind.Unavailable, result.Failure?.Kind);
        Assert.Equal("oauth.http_503", result.Failure?.Code);
        Assert.Equal(1, fixture.Server.RefreshCount);
    }

    [Fact]
    public async Task MalformedRefreshFieldCannotPartiallyActivateLogin()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        var (start, query) = await fixture.Begin();
        fixture.Server.InvalidRefreshField = true;
        fixture.Server.AccessToken = "invalid-replacement-access";
        var result = await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None);
        Assert.Equal("oauth.token_response_invalid", result.ErrorCode);
        Assert.Equal("synthetic-access", await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task VerifiedLoginConfirmsOnlyTrustedWaitingAttemptIncludingAfterRestart()
    {
        using var fixture = new Fixture();
        string trusted = new('a', 64), unrelated = new('b', 64);
        fixture.Operations.Wait(trusted, 1);
        fixture.Operations.Wait(unrelated, 1);
        Assert.True(await fixture.Auth.TrackWaitAsync(new(trusted, 1), CancellationToken.None));
        Assert.False(await fixture.Auth.TrackWaitAsync(new(trusted, 2), CancellationToken.None));
        using var restarted = new ChatGptAuthorization(fixture.Http, fixture.Root, fixture.Clock, fixture.Operations);
        var start = await restarted.BeginLoginAsync(new Uri("http://127.0.0.1:54321/auth/callback"), CancellationToken.None);
        var query = Parse(start.AuthorizationUri!.Query);
        fixture.Server.Nonce = query["nonce"];
        Assert.Null((await restarted.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None)).ErrorCode);
        Assert.Equal([new AiOperationReference(trusted, 1)], fixture.Operations.Confirmed);
    }

    [Fact]
    public async Task OversizedTokenResponseIsRejectedBeforeSessionActivation()
    {
        using var fixture = new Fixture();
        var (start, query) = await fixture.Begin();
        fixture.Server.Oversized = true;
        var result = await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None);
        Assert.Equal("oauth.token_response_invalid", result.ErrorCode);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RefreshCannotActivateAnUnverifiedReplacementIdentity()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        fixture.Server.RefreshIdToken = "synthetic.invalid.token";
        fixture.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(ChatGptSessionState.LoginRequired, (await fixture.Auth.GetStatusAsync(CancellationToken.None)).State);
    }

    [Fact]
    public async Task TransientRefreshFailureIsBoundedAndDoesNotDiscardRenewableSession()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        fixture.Server.RefreshError = "temporarily_unavailable";
        fixture.Server.RefreshStatus = HttpStatusCode.ServiceUnavailable;
        fixture.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(1, fixture.Server.RefreshCount);
        Assert.Equal("oauth.http_503", (await fixture.Auth.GetStatusAsync(CancellationToken.None)).ErrorCode);
        fixture.Server.RefreshError = null;
        fixture.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal("synthetic-access-2", await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task LogoutClearsTokensAndPendingCallbackButRetainsVerifiedRegistration()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        var (start, query) = await fixture.Begin();
        var status = await fixture.Auth.LogoutAsync(CancellationToken.None);
        Assert.Equal(ChatGptSessionState.LoginRequired, status.State);
        Assert.Equal("oauth.local_logout_only", status.ErrorCode);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal("oauth.attempt_invalid", (await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}", CancellationToken.None)).ErrorCode);
        var (_, next) = await fixture.Begin();
        Assert.Equal("oaiapp_synthetic", next["client_id"]);
        Assert.Equal(query["ext_agent_host_id"], next["ext_agent_host_id"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturningLoginCannotReplaceClientOrAccount(bool wrongClient)
    {
        using var fixture = new Fixture();
        await fixture.Login();
        var (start, query) = await fixture.Begin();
        int exchanges = fixture.Server.ExchangeCount;
        fixture.Server.Subject = "different-owner";
        var result = await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}" + (wrongClient ? "&client_id=oaiapp_other" : ""), CancellationToken.None);
        Assert.Equal(wrongClient ? "oauth.client_invalid" : "oauth.subject_invalid", result.ErrorCode);
        Assert.Equal(exchanges + (wrongClient ? 0 : 1), fixture.Server.ExchangeCount);
        Assert.Equal("synthetic-access", await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task InvalidGrantClearsSessionAndRequiresVerifiedReturningLogin()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        fixture.Server.RefreshError = "invalid_grant";
        fixture.Clock.Advance(TimeSpan.FromMinutes(59.5));
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        var status = await fixture.Auth.GetStatusAsync(CancellationToken.None);
        Assert.Equal(ChatGptSessionState.LoginRequired, status.State);
        Assert.Equal("oauth.invalid_grant", status.ErrorCode);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(1, fixture.Server.RefreshCount);
        fixture.Server.RefreshError = null;
        fixture.Server.TokenTime = fixture.Clock.GetUtcNow();
        await fixture.Login();
        Assert.Equal("synthetic-access", await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentReadersShareOneRefreshAndUseRotatedRefreshToken()
    {
        using var fixture = new Fixture();
        await fixture.Login();
        fixture.Clock.Advance(TimeSpan.FromMinutes(59.5));
        var tokens = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => fixture.Auth.GetAccessTokenAsync(CancellationToken.None)));
        Assert.All(tokens, value => Assert.Equal("synthetic-access-1", value));
        Assert.Equal(1, fixture.Server.RefreshCount);
        Assert.Equal("synthetic-refresh", fixture.Server.LastForm!["refresh_token"]);
        Assert.False(fixture.Server.LastForm.ContainsKey("scope"));
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("synthetic-access-2", await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal("synthetic-refresh-1", fixture.Server.LastForm!["refresh_token"]);
    }

    [Theory]
    [InlineData("duplicate", "oauth.callback_invalid")]
    [InlineData("state", "oauth.state_invalid")]
    [InlineData("denied", "oauth.access_denied")]
    [InlineData("client", "oauth.client_invalid")]
    [InlineData("expired", "oauth.attempt_expired")]
    public async Task RejectedCallbackNeverExchangesCode(string scenario, string expected)
    {
        using var fixture = new Fixture();
        var (start, query) = await fixture.Begin();
        string callback = $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic";
        if (scenario == "duplicate") callback += "&%73tate=duplicate";
        if (scenario == "state") callback = callback.Replace(query["state"], "wrong-state", StringComparison.Ordinal);
        if (scenario == "denied") callback += "&error=access_denied";
        if (scenario == "client") callback = callback.Replace("oaiapp_synthetic", "dynamic_agent_client", StringComparison.Ordinal);
        if (scenario == "expired") fixture.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(expected, (await fixture.Auth.CompleteLoginAsync(start.AttemptId, callback, CancellationToken.None)).ErrorCode);
        Assert.Equal(0, fixture.Server.ExchangeCount);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("signature", "oauth.id_token_invalid")]
    [InlineData("issuer", "oauth.id_token_invalid")]
    [InlineData("audience", "oauth.id_token_invalid")]
    [InlineData("expiry", "oauth.id_token_invalid")]
    [InlineData("nonce", "oauth.nonce_invalid")]
    [InlineData("subject", "oauth.subject_invalid")]
    [InlineData("scope", "oauth.scope_missing")]
    public async Task InvalidIdentityOrScopeNeverActivatesSession(string scenario, string expected)
    {
        using var fixture = new Fixture();
        var (start, query) = await fixture.Begin();
        fixture.Server.InvalidClaim = scenario;
        var result = await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None);
        Assert.Equal(expected, result.ErrorCode);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MalformedTokenResponseReturnsSafeFailureAndConsumesCallback()
    {
        using var fixture = new Fixture();
        var (start, query) = await fixture.Begin();
        fixture.Server.MalformedResponse = true;
        string callback = $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic";
        var result = await fixture.Auth.CompleteLoginAsync(start.AttemptId, callback, CancellationToken.None);
        Assert.Equal("oauth.token_response_invalid", result.ErrorCode);
        Assert.Null(await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal("oauth.attempt_invalid", (await fixture.Auth.CompleteLoginAsync(start.AttemptId, callback, CancellationToken.None)).ErrorCode);
        Assert.Equal(1, fixture.Server.ExchangeCount);
    }

    [Fact]
    public async Task OfficialLoginValidatesIdentityAndKeepsTokensOnlyInMemory()
    {
        using var fixture = new Fixture();
        var start = await fixture.Auth.BeginLoginAsync(new Uri("http://127.0.0.1:54321/auth/callback"), CancellationToken.None);
        Assert.Null(start.ErrorCode);
        var query = Parse(start.AuthorizationUri!.Query);
        Assert.Equal("https://auth.openai.com/api/accounts/authorize", start.AuthorizationUri.GetLeftPart(UriPartial.Path));
        Assert.Equal("dynamic_agent_client", query["client_id"]);
        Assert.Equal("AI Video Factory", query["agent_name_hint"]);
        Assert.StartsWith("urn:uuid:", query["ext_agent_host_id"], StringComparison.Ordinal);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Contains("chatgpt.tokens.use.direct", query["scope"], StringComparison.Ordinal);
        fixture.Server.Nonce = query["nonce"];
        var result = await fixture.Auth.CompleteLoginAsync(start.AttemptId,
            $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None);
        Assert.Null(result.ErrorCode);
        Assert.Equal(ChatGptSessionState.Connected, result.State);
        Assert.Equal("synthetic-access", await fixture.Auth.GetAccessTokenAsync(CancellationToken.None));
        Assert.Equal(query["redirect_uri"], fixture.Server.LastForm!["redirect_uri"]);
        Assert.Equal("oaiapp_synthetic", fixture.Server.LastForm["client_id"]);
        Assert.Equal(query["code_challenge"], Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(fixture.Server.LastForm["code_verifier"]))));
        string disk = string.Join("", Directory.GetFiles(fixture.Root).Select(File.ReadAllText));
        Assert.DoesNotContain("synthetic-access", disk, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-refresh", disk, StringComparison.Ordinal);
        using var restarted = new ChatGptAuthorization(fixture.Http, fixture.Root);
        Assert.Null(await restarted.GetAccessTokenAsync(CancellationToken.None));
        var returning = await restarted.BeginLoginAsync(new Uri("http://127.0.0.1:54322/auth/callback"), CancellationToken.None);
        var next = Parse(returning.AuthorizationUri!.Query);
        Assert.Equal("oaiapp_synthetic", next["client_id"]);
        Assert.Equal(query["ext_agent_host_id"], next["ext_agent_host_id"]);
        Assert.NotEqual(query["state"], next["state"]);
        Assert.NotEqual(query["nonce"], next["nonce"]);
        Assert.NotEqual(query["code_challenge"], next["code_challenge"]);
        Assert.False(next.ContainsKey("agent_name_hint"));
    }

    [Fact]
    public async Task MissingSessionRequiresLoginWithoutStartingCodexOrCallingNetwork()
    {
        string root = Directory.CreateTempSubdirectory("chatgpt-auth-test-").FullName;
        try
        {
            using var http = new HttpClient(new NoNetwork());
            using var authorization = new ChatGptAuthorization(http, root);
            IChatGptAuthorization session = authorization;
            Assert.Equal(ChatGptSessionState.LoginRequired, (await session.GetStatusAsync(CancellationToken.None)).State);
            Assert.Null(await session.GetAccessTokenAsync(CancellationToken.None));
            var factory = new CodexProcessSessionFactory(Path.Combine(root, "missing-codex"), new string('0', 64), root,
                session.GetAccessTokenAsync);
            var request = new AiRequest("auth-test", "Return JSON.", "test", "{}", [], 128, 0);
            Assert.Null(await factory.OpenAsync(request, CancellationToken.None));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An unauthenticated session must not use the network.");
    }

    private static Dictionary<string, string> Parse(string query) => query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2)).ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p.ElementAtOrDefault(1) ?? ""));

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("chatgpt-auth-test-").FullName;
        public OAuthServer Server { get; } = new();
        public Clock Clock { get; } = new();
        public Operations Operations { get; } = new();
        public HttpClient Http { get; }
        public ChatGptAuthorization Auth { get; }
        public Fixture()
        {
            Http = new HttpClient(Server);
            Auth = new ChatGptAuthorization(Http, Root, Clock, Operations);
        }
        public async Task<(ChatGptLoginStart Start, Dictionary<string, string> Query)> Begin()
        {
            var start = await Auth.BeginLoginAsync(new Uri("http://127.0.0.1:54321/auth/callback"), CancellationToken.None);
            var query = Parse(start.AuthorizationUri!.Query);
            Server.Nonce = query["nonce"];
            return (start, query);
        }
        public async Task Login()
        {
            var (start, query) = await Begin();
            Assert.Null((await Auth.CompleteLoginAsync(start.AttemptId,
                $"?code=synthetic-code&state={query["state"]}&client_id=oaiapp_synthetic", CancellationToken.None)).ErrorCode);
        }
        public void Dispose() { Auth.Dispose(); Http.Dispose(); Directory.Delete(Root, true); }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class Operations : IAiOperationStore
    {
        private readonly Dictionary<string, AiOperation> items = new();
        public List<AiOperationReference> Confirmed { get; } = [];
        public void Wait(string key, int attempt) => items[key] = new(key, AiOperationStatus.Completed,
            new(null, null, new(AiFailureKind.AuthenticationRequired, "codex.authentication_required", "Login required.")), attempt);
        public Task<IReadOnlyList<AiOperation>> GetHistoryAsync(string key, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<AiOperation>>(items.TryGetValue(key, out var item) ? [item] : []);
        public Task<bool> ConfirmAuthenticationAsync(string key, int attempt, CancellationToken token)
        {
            bool matches = items.TryGetValue(key, out var item) && item.AttemptNumber == attempt;
            if (matches) Confirmed.Add(new(key, attempt));
            return Task.FromResult(matches);
        }
        public Task<AiOperation?> TryBeginAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task CompleteAsync(string key, AiReply reply, CancellationToken token) => throw new NotSupportedException();
        public Task CompleteAttemptAsync(string key, int attempt, AiReply reply, CancellationToken token) => throw new NotSupportedException();
        public Task<bool> TryResumeAsync(string key, int attempt, DateTimeOffset now, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class OAuthServer : HttpMessageHandler
    {
        private readonly RSA rsa = RSA.Create(2048);
        public string Nonce { get; set; } = "";
        public string Subject { get; set; } = "synthetic-owner";
        public bool MalformedResponse { get; set; }
        public bool Oversized { get; set; }
        public bool InvalidRefreshField { get; set; }
        public string AccessToken { get; set; } = "synthetic-access";
        public string? InvalidClaim { get; set; }
        public int ExchangeCount { get; private set; }
        public int RefreshCount { get; private set; }
        public string? RefreshIdToken { get; set; }
        public string? RefreshError { get; set; }
        public HttpStatusCode RefreshStatus { get; set; } = HttpStatusCode.BadRequest;
        public DateTimeOffset TokenTime { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, string>? LastForm { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("auth.openai.com", request.RequestUri!.Host);
            if (request.RequestUri.AbsolutePath == "/.well-known/openid-configuration")
                return Json(new { issuer = "https://auth.openai.com", jwks_uri = "https://auth.openai.com/.well-known/jwks.json" });
            var key = new RsaSecurityKey(rsa) { KeyId = "synthetic-key" };
            if (request.RequestUri.AbsolutePath == "/.well-known/jwks.json")
            {
                var publicKey = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "synthetic-key" };
                return Json(new { keys = new[] { JsonWebKeyConverter.ConvertFromRSASecurityKey(publicKey) } });
            }
            Assert.Equal("/api/accounts/oauth/token", request.RequestUri.AbsolutePath);
            ExchangeCount++;
            LastForm = Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (LastForm["grant_type"] == "refresh_token")
            {
                RefreshCount++;
                await Task.Delay(20, cancellationToken);
                if (RefreshError is not null)
                {
                    var error = Json(new { error = RefreshError, error_description = "private provider diagnostic" });
                    error.StatusCode = RefreshStatus;
                    return error;
                }
                var refreshed = new Dictionary<string, object> { ["access_token"] = "synthetic-access-" + RefreshCount,
                    ["refresh_token"] = "synthetic-refresh-" + RefreshCount, ["expires_in"] = 3600, ["token_type"] = "Bearer" };
                if (RefreshIdToken is not null) refreshed["id_token"] = RefreshIdToken;
                return Json(refreshed);
            }
            if (MalformedResponse) return new(HttpStatusCode.OK) { Content = new StringContent("{private-invalid-response") };
            using var otherKey = RSA.Create(2048);
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = InvalidClaim == "issuer" ? "https://wrong.invalid" : "https://auth.openai.com",
                Audience = InvalidClaim == "audience" ? "wrong-client" : "oaiapp_synthetic",
                Claims = new Dictionary<string, object> { ["sub"] = InvalidClaim == "subject" ? "" : Subject,
                    ["nonce"] = InvalidClaim == "nonce" ? "wrong-nonce" : Nonce },
                Expires = TokenTime.UtcDateTime.AddHours(InvalidClaim == "expiry" ? -1 : 1),
                IssuedAt = TokenTime.UtcDateTime.AddHours(-2), NotBefore = TokenTime.UtcDateTime.AddHours(-2),
                SigningCredentials = new SigningCredentials(InvalidClaim == "signature" ? new RsaSecurityKey(otherKey) { KeyId = key.KeyId } : key, SecurityAlgorithms.RsaSha256)
            });
            return Json(new { access_token = Oversized ? new string('x', 70_000) : AccessToken, refresh_token = InvalidRefreshField ? (object)42 : "synthetic-refresh", id_token = token,
                expires_in = 3600, token_type = "Bearer", scope = InvalidClaim == "scope" ? "openid" : "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct" });
        }
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
        protected override void Dispose(bool disposing) { if (disposing) rsa.Dispose(); base.Dispose(disposing); }
    }
}
