using System.Net;
using System.Text.RegularExpressions;
using VideoFactory.Bot.Authentication;
using VideoFactory.VideoProduction.Application.Ai;
using VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

namespace VideoFactory.Bot.Tests;

public sealed class ChatGptBrowserLoginTests
{
    [Fact]
    public async Task BrowserCallbackRequiresSameOriginCookieAndCsrfBeforeCodeExchange()
    {
        using var login = new ChatGptBrowserLogin();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int exchanges = 0;
        string? callback = null;
        var running = login.RunAsync((request, _) =>
        {
            if (request.Command == "begin") return Task.FromResult(new CodexAuthResponse(Login:
                new(Guid.NewGuid(), new Uri("https://auth.openai.com/api/accounts/authorize?state=synthetic-state"))));
            exchanges++;
            callback = request.CallbackQuery;
            return Task.FromResult(new CodexAuthResponse(Status: new(ChatGptSessionState.Connected)));
        }, _ => { }, deadline.Token);
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, CookieContainer = new CookieContainer(), UseProxy = false };
        using var http = new HttpClient(handler);
        string origin = login.RedirectUri.GetLeftPart(UriPartial.Authority);
        var redirect = await http.GetAsync(login.RedirectUri + "?code=synthetic-code&state=synthetic-state", deadline.Token);
        Assert.Equal(HttpStatusCode.SeeOther, redirect.StatusCode);
        var page = await http.GetAsync(origin + "/auth/confirm", deadline.Token);
        string html = await page.Content.ReadAsStringAsync(deadline.Token);
        string csrf = Regex.Match(html, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(csrf);
        Assert.DoesNotContain("synthetic-code", html, StringComparison.Ordinal);
        Assert.Equal("same-origin", page.Headers.GetValues("Referrer-Policy").Single());
        using var rejected = new HttpRequestMessage(HttpMethod.Post, origin + "/auth/complete")
        { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf }) };
        rejected.Headers.Add("Origin", "http://attacker.invalid");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(rejected, deadline.Token)).StatusCode);
        Assert.Equal(0, exchanges);
        using var accepted = new HttpRequestMessage(HttpMethod.Post, origin + "/auth/complete")
        { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf }) };
        accepted.Headers.Add("Origin", origin);
        Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(accepted, deadline.Token)).StatusCode);
        Assert.Equal(ChatGptSessionState.Connected, (await running).Status!.State);
        Assert.Equal(1, exchanges);
        Assert.Equal("?code=synthetic-code&state=synthetic-state", callback);
    }
}
