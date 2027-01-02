using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.Bot.Authentication;

/// <summary>Одноразовый loopback-listener браузерного входа с подтверждением через same-origin POST.</summary>
public sealed class ChatGptBrowserLogin : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly string cookie = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly string csrf = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>Точный callback URI уже запущенного listener; не содержит секретных параметров.</summary>
    public Uri RedirectUri { get; }

    /// <summary>Привязывает listener к 127.0.0.1 до открытия браузера.</summary>
    public ChatGptBrowserLogin()
    {
        // HttpListener не поддерживает порт 0; при проигранной гонке резервирования вход не начинается.
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        RedirectUri = new($"http://127.0.0.1:{port}/auth/callback");
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
    }

    /// <summary>Открывает браузер и передаёт callback только после проверки Origin, cookie и CSRF. Аргументы не допускают null.</summary>
    public async Task<CodexAuthResponse> RunAsync(Func<CodexAuthRequest, CancellationToken, Task<CodexAuthResponse>> send,
        Action<Uri> openBrowser, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        using var stop = deadline.Token.Register(listener.Stop);
        var start = await send(new("begin", RedirectUri.AbsoluteUri), deadline.Token);
        if (start.Login?.AuthorizationUri is not { } authorization) return start;
        if (authorization.Scheme != "https" || authorization.Host != "auth.openai.com"
            || authorization.AbsolutePath != "/api/accounts/authorize") return new(ErrorCode: "oauth.authorize_uri_invalid");
        string? expectedState = HttpUtility.ParseQueryString(authorization.Query)["state"];
        if (string.IsNullOrEmpty(expectedState)) return new(ErrorCode: "oauth.state_missing");
        openBrowser(authorization);
        string? callback = null;
        string origin = RedirectUri.GetLeftPart(UriPartial.Authority);
        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(deadline.Token);
                var request = context.Request;
                var response = context.Response;
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["Referrer-Policy"] = "same-origin";
                response.Headers["Content-Security-Policy"] = "default-src 'none'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
                response.Headers["X-Content-Type-Options"] = "nosniff";
                if (request.Url?.GetLeftPart(UriPartial.Authority) != origin || !IPAddress.IsLoopback(request.RemoteEndPoint.Address))
                { await Reply(response, 403, "Запрос отклонён.", deadline.Token); continue; }
                if (request.HttpMethod == "GET" && request.Url.AbsolutePath == "/auth/callback")
                {
                    if (callback is not null || request.Url.Query.Length > 16_384 || request.QueryString["state"] != expectedState)
                    { await Reply(response, 400, "Недействительный callback.", deadline.Token); continue; }
                    callback = request.Url.Query;
                    // Strict теряется в redirect-цепочке, начатой на сайте провайдера; POST защищён Origin и CSRF.
                    response.Headers["Set-Cookie"] = $"vf_oauth={cookie}; HttpOnly; SameSite=Lax; Path=/auth/; Max-Age=300";
                    response.Headers["Referrer-Policy"] = "no-referrer";
                    response.RedirectLocation = "/auth/confirm";
                    response.StatusCode = 303;
                    response.Close();
                    continue;
                }
                bool validCookie = request.Cookies["vf_oauth"]?.Value == cookie;
                if (request.HttpMethod == "GET" && request.Url.AbsolutePath == "/auth/confirm" && callback is not null && validCookie)
                {
                    string html = "<!doctype html><html lang=\"ru\"><meta charset=\"utf-8\"><title>AI Video Factory</title>"
                        + "<h1>Завершить вход в AI Video Factory</h1><form method=\"post\" action=\"/auth/complete\">"
                        + $"<input type=\"hidden\" name=\"csrf\" value=\"{csrf}\"><button type=\"submit\">Подтвердить вход</button></form></html>";
                    await Reply(response, 200, html, deadline.Token, html: true);
                    continue;
                }
                if (request.HttpMethod == "POST" && request.Url.AbsolutePath == "/auth/complete" && callback is not null
                    && validCookie && request.Headers["Origin"] == origin && request.ContentType == "application/x-www-form-urlencoded"
                    && request.ContentLength64 is > 0 and <= 1024)
                {
                    byte[] body = new byte[(int)request.ContentLength64];
                    using var bodyDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    bodyDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await request.InputStream.ReadExactlyAsync(body, bodyDeadline.Token);
                    var form = HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body));
                    if (form.Count == 1 && form["csrf"] == csrf)
                    {
                        var result = await send(new("complete", AttemptId: start.Login.AttemptId, CallbackQuery: callback), deadline.Token);
                        callback = null;
                        response.Headers["Set-Cookie"] = "vf_oauth=; HttpOnly; SameSite=Lax; Path=/auth/; Max-Age=0";
                        bool success = result.ErrorCode is null && result.Status?.ErrorCode is null;
                        await Reply(response, success ? 200 : 400,
                            success ? "Вход подтверждён. Можно закрыть эту вкладку." : "Вход не подтверждён. Проверьте состояние в приложении.", deadline.Token);
                        return result;
                    }
                }
                await Reply(response, 403, "Запрос отклонён.", deadline.Token);
            }
        }
        catch (Exception exception) when (deadline.IsCancellationRequested && exception is HttpListenerException or OperationCanceledException or ObjectDisposedException)
        { return new(ErrorCode: cancellationToken.IsCancellationRequested ? "oauth.cancelled" : "oauth.attempt_expired"); }
        finally { listener.Stop(); }
    }

    private static async Task Reply(HttpListenerResponse response, int status, string text, CancellationToken token, bool html = false)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = status;
        response.ContentType = (html ? "text/html" : "text/plain") + "; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        try { await response.OutputStream.WriteAsync(bytes, token); }
        finally { response.Close(); }
    }

    /// <summary>Останавливает listener и освобождает его порт.</summary>
    public void Dispose() => listener.Close();
}
