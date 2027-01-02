using VideoFactory.VideoProduction.Application.Ai;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

/// <summary>Владеет OAuth-сессией основного приложения; токены существуют только в памяти процесса.</summary>
public sealed class ChatGptAuthorization : IChatGptAuthorization, IChatGptAuthenticationRecovery, IDisposable
{
    private const string Issuer = "https://auth.openai.com";
    private const string Resource = "https://api.openai.com/v1";
    private readonly HttpClient http;
    private readonly TimeProvider clock;
    private readonly IAiOperationStore? operations;
    private readonly ChatGptRegistrationFile registrationFile;
    private readonly ConfigurationManager<OpenIdConnectConfiguration> configuration;
    private readonly SemaphoreSlim gate = new(1, 1);
    private PendingLogin? pending;
    private string? accessToken;
    private string? refreshToken;
    private ChatGptRegistration? activeRegistration;
    private string? activeNonce;
    private DateTimeOffset? expiresAt;
    private string? errorCode;
    private DateTimeOffset retryAfter;

    /// <summary>Создаёт сессию; http и каталог регистрации не допускают null; null для часов означает системное время, для operations — отсутствие восстановления заданий.</summary>
    public ChatGptAuthorization(HttpClient http, string registrationDirectory, TimeProvider? timeProvider = null, IAiOperationStore? operations = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrWhiteSpace(registrationDirectory);
        this.http = http;
        clock = timeProvider ?? TimeProvider.System;
        this.operations = operations;
        registrationFile = new(registrationDirectory);
        configuration = new(Issuer + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(),
            new OpenAiOAuthDocuments(http));
    }

    /// <inheritdoc />
    public async Task<ChatGptSessionStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try { return Status(); }
        finally { gate.Release(); }
    }

    /// <inheritdoc />
    public async Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (accessToken is null) return null;
            if (expiresAt > clock.GetUtcNow().AddMinutes(1)) return accessToken;
            if (retryAfter > clock.GetUtcNow()) return expiresAt > clock.GetUtcNow() ? accessToken : null;
            if (refreshToken is null || activeRegistration is null) return expiresAt > clock.GetUtcNow() ? accessToken : null;
            retryAfter = clock.GetUtcNow().AddSeconds(30);
            using var response = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["client_id"] = activeRegistration.ClientId!,
                ["refresh_token"] = refreshToken, ["resource"] = Resource
            }, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string code = await ReadErrorAsync(response, cancellationToken);
                if (code is "oauth.invalid_grant" or "oauth.invalid_client" or "oauth.unauthorized_client") ClearSession();
                if (response.Headers.RetryAfter is { } retry)
                {
                    TimeSpan delay = retry.Delta ?? (retry.Date - clock.GetUtcNow()) ?? TimeSpan.FromSeconds(30);
                    retryAfter = clock.GetUtcNow().AddSeconds(Math.Clamp(delay.TotalSeconds, 30, 300));
                }
                Failed(code);
                return null;
            }
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            if (!TryReadAccessToken(root, out string? nextAccess, out int seconds)
                || root.TryGetProperty("scope", out var scope) && !(scope.GetString() ?? "").Split(' ').Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal))
            { ClearSession(); Failed("oauth.token_response_invalid"); return null; }
            if (root.TryGetProperty("id_token", out var identity))
            {
                var validation = await ValidateIdentityAsync(identity.GetString(), activeRegistration.ClientId!, cancellationToken);
                if (!validation.IsValid || validation.ClaimsIdentity.FindFirst("sub")?.Value != activeRegistration.Subject
                    || validation.ClaimsIdentity.FindFirst("nonce") is { } nonce && nonce.Value != activeNonce)
                { ClearSession(); Failed("oauth.id_token_invalid"); return null; }
            }
            string? nextRefresh = root.TryGetProperty("refresh_token", out var replacement) ? replacement.GetString() : refreshToken;
            if (nextRefresh is not null && string.IsNullOrWhiteSpace(nextRefresh))
            { ClearSession(); Failed("oauth.token_response_invalid"); return null; }
            accessToken = nextAccess;
            refreshToken = nextRefresh;
            expiresAt = clock.GetUtcNow().AddSeconds(seconds);
            errorCode = null;
            retryAfter = default;
            return accessToken;
        }
        catch (HttpRequestException) { Failed("oauth.network_unavailable"); return null; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { Failed("oauth.timeout"); return null; }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { ClearSession(); Failed("oauth.token_response_invalid"); return null; }
        finally { gate.Release(); }
    }

    /// <inheritdoc />
    public async Task<ChatGptLoginStart> BeginLoginAsync(Uri redirectUri, CancellationToken cancellationToken)
    {
        if (!redirectUri.IsAbsoluteUri || redirectUri.Scheme != "http" || redirectUri.Host != "127.0.0.1"
            || redirectUri.AbsolutePath != "/auth/callback" || redirectUri.Query.Length != 0 || redirectUri.Fragment.Length != 0
            || redirectUri.UserInfo.Length != 0)
            return new(Guid.Empty, null, "oauth.redirect_invalid");
        await gate.WaitAsync(cancellationToken);
        try
        {
            var registration = await registrationFile.LoadAsync(cancellationToken);
            var login = new PendingLogin(Guid.NewGuid(), RandomValue(), RandomValue(), RandomValue(), redirectUri, registration,
                clock.GetUtcNow().AddMinutes(5));
            pending = login;
            var parameters = new Dictionary<string, string>
            {
                ["client_id"] = registration.ClientId ?? "dynamic_agent_client", ["ext_agent_host_id"] = registration.HostId,
                ["response_type"] = "code", ["redirect_uri"] = redirectUri.AbsoluteUri,
                ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct", ["resource"] = Resource,
                ["state"] = login.State, ["nonce"] = login.Nonce, ["code_challenge_method"] = "S256",
                ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(login.Verifier)))
            };
            if (registration.ClientId is null) parameters["agent_name_hint"] = "AI Video Factory";
            return new(login.Id, new Uri(Issuer + "/api/accounts/authorize?" + string.Join("&",
                parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)))));
        }
        finally { gate.Release(); }
    }

    /// <inheritdoc />
    public async Task<ChatGptSessionStatus> CompleteLoginAsync(Guid attemptId, string callbackQuery, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var login = pending;
            if (login is null || login.Id != attemptId) return Failed("oauth.attempt_invalid");
            pending = null;
            if (login.Deadline <= clock.GetUtcNow()) return Failed("oauth.attempt_expired");
            var query = ParseParameters(callbackQuery);
            if (query is null) return Failed("oauth.callback_invalid");
            if (!query.TryGetValue("state", out string? state) || !FixedEquals(state, login.State)) return Failed("oauth.state_invalid");
            if (query.ContainsKey("error")) return Failed("oauth.access_denied");
            string? client = login.Registration.ClientId;
            if (query.TryGetValue("client_id", out var returnedClient))
            {
                if (client is not null && client != returnedClient) return Failed("oauth.client_invalid");
                client = returnedClient;
            }
            if (client is null || !client.StartsWith("oaiapp_", StringComparison.Ordinal) || client.Length > 256)
                return Failed("oauth.client_invalid");
            if (!query.TryGetValue("code", out string? code) || string.IsNullOrWhiteSpace(code)) return Failed("oauth.code_missing");
            using var response = await PostTokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = client, ["code"] = code,
                ["code_verifier"] = login.Verifier, ["redirect_uri"] = login.Redirect.AbsoluteUri, ["resource"] = Resource
            }, cancellationToken);
            if (!response.IsSuccessStatusCode) return Failed(await ReadErrorAsync(response, cancellationToken));
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            var validated = await ValidateIdentityAsync(root.GetProperty("id_token").GetString(), client, cancellationToken);
            if (!validated.IsValid) return Failed("oauth.id_token_invalid");
            string? nonce = validated.ClaimsIdentity.FindFirst("nonce")?.Value;
            string? subject = validated.ClaimsIdentity.FindFirst("sub")?.Value;
            if (nonce is null || !FixedEquals(nonce, login.Nonce)) return Failed("oauth.nonce_invalid");
            if (string.IsNullOrWhiteSpace(subject) || login.Registration.Subject is not null && login.Registration.Subject != subject)
                return Failed("oauth.subject_invalid");
            var latestRegistration = await registrationFile.LoadAsync(cancellationToken);
            var verifiedRegistration = latestRegistration with { ClientId = client, Subject = subject };
            // Проверенная идентичность регистрации сохраняется даже без разрешения расходовать ChatGPT plan.
            await registrationFile.SaveAsync(verifiedRegistration, cancellationToken);
            if (!(root.GetProperty("scope").GetString() ?? "").Split(' ').Contains("chatgpt.tokens.use.direct", StringComparer.Ordinal))
                return Failed("oauth.scope_missing");
            if (!TryReadAccessToken(root, out string? token, out int seconds))
                return Failed("oauth.token_response_invalid");
            string? nextRefresh = root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null;
            if (nextRefresh is not null && string.IsNullOrWhiteSpace(nextRefresh)) return Failed("oauth.token_response_invalid");
            activeRegistration = verifiedRegistration;
            activeNonce = login.Nonce;
            accessToken = token;
            refreshToken = nextRefresh;
            expiresAt = clock.GetUtcNow().AddSeconds(seconds);
            errorCode = null;
            retryAfter = default;
            await ConfirmWaitsAsync(verifiedRegistration, cancellationToken);
            return Status();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return Failed("oauth.token_response_invalid"); }
        catch (HttpRequestException) { return Failed("oauth.network_unavailable"); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Failed("oauth.timeout"); }
        finally { gate.Release(); }
    }

    internal static Dictionary<string, string>? ParseParameters(string query)
    {
        if (query.Length > 16_384) return null;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length != 2 || !result.TryAdd(WebUtility.UrlDecode(pair[0]), WebUtility.UrlDecode(pair[1]))) return null;
        }
        return result;
    }

    /// <inheritdoc />
    public async Task<ChatGptSessionStatus> LogoutAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            ClearSession();
            pending = null;
            return Failed("oauth.local_logout_only");
        }
        finally { gate.Release(); }
    }

    /// <inheritdoc />
    public async Task<bool> TrackWaitAsync(AiOperationReference operation, CancellationToken cancellationToken)
    {
        if (operations is null || operation.Key.Length != 64 || !operation.Key.All(Uri.IsHexDigit) || operation.AttemptNumber < 1) return false;
        await gate.WaitAsync(cancellationToken);
        try
        {
            var latest = (await operations.GetHistoryAsync(operation.Key, cancellationToken)).LastOrDefault();
            if (latest?.AttemptNumber != operation.AttemptNumber || latest.Status != AiOperationStatus.Completed
                || latest.Reply?.Failure?.Kind != AiFailureKind.AuthenticationRequired
                || latest.Reply.Failure.Code is not ("codex.authentication_required" or "unauthorized"
                    or "codex.httpConnectionFailed.401" or "codex.responseStreamConnectionFailed.401")) return false;
            var registration = await registrationFile.LoadAsync(cancellationToken);
            var waits = (registration.Waits ?? []).Where(w => w.Key != operation.Key).ToList();
            if (waits.Count >= 128) return false;
            waits.Add(new(operation.Key, operation.AttemptNumber, registration.ClientId, registration.Subject));
            await registrationFile.SaveAsync(registration with { Waits = waits.ToArray() }, cancellationToken);
            return true;
        }
        finally { gate.Release(); }
    }

    private async Task ConfirmWaitsAsync(ChatGptRegistration registration, CancellationToken token)
    {
        if (operations is null || registration.Waits is not { Length: > 0 } waits) return;
        foreach (var wait in waits)
        {
            // Первичная регистрация тоже привязана к этому закрытому каталогу и локальному владельцу Host.
            if (wait.ClientId is not null && (wait.ClientId != registration.ClientId || wait.Subject != registration.Subject)) continue;
            await operations.ConfirmAuthenticationAsync(wait.Key, wait.AttemptNumber, token);
        }
        await registrationFile.SaveAsync(registration with { Waits = null }, token);
    }

    private ChatGptSessionStatus Status() => new(accessToken is not null && expiresAt > clock.GetUtcNow()
        ? ChatGptSessionState.Connected : refreshToken is not null ? ChatGptSessionState.TemporarilyUnavailable : ChatGptSessionState.LoginRequired, expiresAt, errorCode);
    private ChatGptSessionStatus Failed(string code) { errorCode = code; return Status(); }
    private void ClearSession() { accessToken = null; refreshToken = null; expiresAt = null; activeRegistration = null; activeNonce = null; }

    private async Task<TokenValidationResult> ValidateIdentityAsync(string? token, string client, CancellationToken cancellationToken)
    {
        var metadata = await configuration.GetConfigurationAsync(cancellationToken);
        return await new JsonWebTokenHandler { MapInboundClaims = false, MaximumTokenSizeInBytes = 32_768 }.ValidateTokenAsync(token,
            new TokenValidationParameters
            {
                ValidIssuer = Issuer, ValidAudience = client, IssuerSigningKeys = metadata.SigningKeys,
                ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, RequireExpirationTime = true,
                RequireSignedTokens = true, ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero,
                LifetimeValidator = (notBefore, expires, _, _) => expires is not null && expires > clock.GetUtcNow().UtcDateTime
                    && (notBefore is null || notBefore <= clock.GetUtcNow().UtcDateTime),
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256]
            });
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
            if (json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                && error.GetString() is "invalid_grant" or "invalid_client" or "unauthorized_client" or "access_denied" or "invalid_scope")
                return "oauth." + error.GetString();
        }
        catch (JsonException) { }
        return "oauth.http_" + (int)response.StatusCode;
    }
    private static string RandomValue() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    private static bool FixedEquals(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static bool TryReadAccessToken(JsonElement root, out string? token, out int seconds)
    {
        token = root.GetProperty("access_token").GetString();
        seconds = 0;
        return !string.IsNullOrWhiteSpace(token) && string.Equals(root.GetProperty("token_type").GetString(), "Bearer", StringComparison.OrdinalIgnoreCase)
            && root.GetProperty("expires_in").TryGetInt32(out seconds) && seconds > 0 && seconds <= 604_800;
    }

    private async Task<HttpResponseMessage> PostTokenAsync(Dictionary<string, string> form, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Issuer + "/api/accounts/oauth/token")
        { Content = new FormUrlEncodedContent(form) };
        return await OpenAiOAuthDocuments.SendBoundedAsync(http, request, token);
    }

    private sealed record PendingLogin(Guid Id, string State, string Nonce, string Verifier, Uri Redirect,
        ChatGptRegistration Registration, DateTimeOffset Deadline)
    {
        public override string ToString() => "PendingLogin";
    }

    /// <summary>Освобождает локальное состояние сессии.</summary>
    public void Dispose() { accessToken = null; refreshToken = null; pending = null; gate.Dispose(); }
}
