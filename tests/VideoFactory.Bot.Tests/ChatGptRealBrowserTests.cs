using System.Diagnostics;
using System.Net.WebSockets;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VideoFactory.Bot.Authentication;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.Bot.Tests;

public sealed class ChatGptRealBrowserTests
{
    [BrowserFact]
    public async Task RealBrowserPreservesPostOriginAndRejectsMissingCookieAndInvalidCsrf()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var login = new ChatGptBrowserLogin();
        int exchanges = 0;
        var running = login.RunAsync((request, _) =>
        {
            if (request.Command == "begin") return Task.FromResult(new CodexAuthResponse(Login:
                new(Guid.NewGuid(), new Uri("https://auth.openai.com/api/accounts/authorize?state=synthetic-browser-state"))));
            exchanges++;
            return Task.FromResult(new CodexAuthResponse(Status: new(ChatGptSessionState.Connected)));
        }, _ => { }, deadline.Token);
        await using var browser = await Browser.Start(deadline.Token);
        string origin = login.RedirectUri.GetLeftPart(UriPartial.Authority);
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int issuerPort = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        using var issuer = new HttpListener();
        issuer.Prefixes.Add($"http://localhost:{issuerPort}/");
        issuer.Start();
        Task redirect = RedirectFromOtherSite(issuer, login.RedirectUri + "?code=synthetic-browser-code&state=synthetic-browser-state", deadline.Token);
        await browser.Call("Page.navigate", new { url = $"http://localhost:{issuerPort}/signin" });
        await browser.Until("location.hostname === 'localhost' && document.querySelector('a') !== null");
        await browser.Evaluate("document.querySelector('a').click(); true");
        await redirect;
        await browser.Until($"location.href === '{origin}/auth/confirm' && document.readyState === 'complete'");
        Assert.True((await browser.Evaluate("document.querySelector('form') !== null")).GetBoolean(), "Cross-site OAuth redirect must reach the confirmation form.");
        Assert.Equal(origin + "/auth/confirm", (await browser.Evaluate("location.href")).GetString());
        Assert.Equal("", (await browser.Evaluate("document.cookie")).GetString());
        await browser.Evaluate("document.querySelector('[name=csrf]').value='wrong'; document.querySelector('form').requestSubmit(); true");
        await browser.Until("document.body?.textContent.includes('Запрос отклонён.') === true");
        await browser.Call("Page.navigate", new { url = origin + "/auth/confirm" });
        await browser.Until("document.querySelector('form') !== null");
        var cookies = await browser.Call("Network.getCookies", new { urls = new[] { origin + "/auth/confirm" } });
        Assert.Equal("Lax", cookies.GetProperty("cookies")[0].GetProperty("sameSite").GetString());
        string cookie = cookies.GetProperty("cookies")[0].GetProperty("value").GetString()!;
        await browser.Call("Network.deleteCookies", new { name = "vf_oauth", url = origin + "/auth/confirm" });
        await browser.Evaluate("document.querySelector('form').requestSubmit(); true");
        await browser.Until("document.body?.textContent.includes('Запрос отклонён.') === true");
        Assert.Equal(0, exchanges);
        await browser.Call("Network.setCookie", new { name = "vf_oauth", value = cookie, url = origin, path = "/auth/", httpOnly = true, sameSite = "Lax" });
        await browser.Call("Page.navigate", new { url = origin + "/auth/confirm" });
        await browser.Until("document.querySelector('form') !== null");
        string csrf = (await browser.Evaluate("document.querySelector('[name=csrf]').value")).GetString()!;
        string foreign = "<form method=post action='" + origin + "/auth/complete'><input name=csrf value='" + csrf + "'></form>";
        await browser.Call("Page.navigate", new { url = "data:text/html," + Uri.EscapeDataString(foreign) });
        await browser.Until("location.protocol === 'data:' && document.querySelector('form') !== null");
        await browser.Evaluate("document.querySelector('form').requestSubmit(); true");
        await browser.Until("document.body?.textContent.includes('Запрос отклонён.') === true");
        Assert.Equal(0, exchanges);
        await browser.Call("Page.navigate", new { url = origin + "/auth/confirm" });
        await browser.Until("document.querySelector('form') !== null");
        await browser.Evaluate("document.querySelector('form').requestSubmit(); true");
        Assert.Equal(ChatGptSessionState.Connected, (await running.WaitAsync(deadline.Token)).Status!.State);
        Assert.Equal(1, exchanges);
    }

    private static async Task RedirectFromOtherSite(HttpListener listener, string location, CancellationToken token)
    {
        var context = await listener.GetContextAsync().WaitAsync(token);
        byte[] page = Encoding.UTF8.GetBytes("<!doctype html><a href='/authorize'>Authorize synthetic account</a>");
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = page.Length;
        await context.Response.OutputStream.WriteAsync(page, token);
        context.Response.Close();
        do
        {
            context = await listener.GetContextAsync().WaitAsync(token);
            if (context.Request.Url!.AbsolutePath == "/authorize") break;
            context.Response.StatusCode = 404;
            context.Response.Close();
        } while (true);
        context.Response.StatusCode = 303;
        context.Response.RedirectLocation = location;
        context.Response.Close();
    }

    private sealed class BrowserFactAttribute : FactAttribute
    {
        public BrowserFactAttribute()
        {
            if (!File.Exists(Browser.Executable)) Skip = "Set CODEX_AUTH_BROWSER to a Chromium/Edge executable for real browser acceptance.";
        }
    }

    private sealed class Browser : IAsyncDisposable
    {
        public static string Executable => Environment.GetEnvironmentVariable("CODEX_AUTH_BROWSER")
            ?? (OperatingSystem.IsWindows() ? @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe" : "/usr/bin/chromium");
        private readonly string directory = Directory.CreateTempSubdirectory("oauth-browser-").FullName;
        private readonly ClientWebSocket socket = new();
        private readonly CancellationToken token;
        private Process? process;
        private int sequence;
        private string? session;
        private Browser(CancellationToken token) { this.token = token; }
        public static async Task<Browser> Start(CancellationToken token)
        {
            var browser = new Browser(token);
            try
            {
                var start = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true };
                foreach (string argument in new[] { "--headless", "--disable-gpu", "--no-first-run", "--no-default-browser-check",
                    "--remote-debugging-port=0", "--user-data-dir=" + browser.directory, "about:blank" }) start.ArgumentList.Add(argument);
                browser.process = Process.Start(start)!;
                string marker = Path.Combine(browser.directory, "DevToolsActivePort");
                while (!File.Exists(marker)) await Task.Delay(50, token);
                string[] endpoint = await File.ReadAllLinesAsync(marker, token);
                await browser.socket.ConnectAsync(new Uri("ws://127.0.0.1:" + endpoint[0] + endpoint[1]), token);
                var target = await browser.Call("Target.createTarget", new { url = "about:blank" });
                var attached = await browser.Call("Target.attachToTarget", new { targetId = target.GetProperty("targetId").GetString(), flatten = true });
                browser.session = attached.GetProperty("sessionId").GetString();
                await browser.Call("Page.enable", new { });
                await browser.Call("Network.enable", new { });
                return browser;
            }
            catch { await browser.DisposeAsync(); throw; }
        }
        public async Task<JsonElement> Call(string method, object parameters)
        {
            int id = ++sequence;
            byte[] command = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters, sessionId = session },
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            await socket.SendAsync(command, WebSocketMessageType.Text, true, token);
            while (true)
            {
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[8192];
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(chunk, token);
                    await buffer.WriteAsync(chunk.AsMemory(0, result.Count), token);
                } while (!result.EndOfMessage);
                using var json = JsonDocument.Parse(buffer.ToArray());
                if (!json.RootElement.TryGetProperty("id", out var received) || received.GetInt32() != id) continue;
                Assert.False(json.RootElement.TryGetProperty("error", out _), "Browser protocol request failed.");
                return json.RootElement.GetProperty("result").Clone();
            }
        }
        public async Task<JsonElement> Evaluate(string expression)
        {
            var result = await Call("Runtime.evaluate", new { expression, awaitPromise = true, returnByValue = true });
            return result.GetProperty("result").GetProperty("value").Clone();
        }
        public async Task Until(string expression)
        {
            while (!(await Evaluate(expression)).GetBoolean()) await Task.Delay(50, token);
        }
        public async ValueTask DisposeAsync()
        {
            if (process is not null)
            {
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                if (!process.HasExited && socket.State == WebSocketState.Open)
                {
                    try
                    {
                        byte[] close = JsonSerializer.SerializeToUtf8Bytes(new { id = ++sequence, method = "Browser.close" });
                        await socket.SendAsync(close, WebSocketMessageType.Text, true, shutdown.Token);
                        await process.WaitForExitAsync(shutdown.Token);
                    }
                    catch (Exception exception) when (exception is WebSocketException or OperationCanceledException) { }
                }
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                process.Dispose();
            }
            socket.Dispose();
            for (int retry = 0; ; retry++)
            {
                try { Directory.Delete(directory, true); break; }
                catch (IOException) when (retry < 50) { await Task.Delay(100); }
            }
        }
    }
}
