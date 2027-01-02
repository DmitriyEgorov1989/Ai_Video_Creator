using System.Text.Json;
using Microsoft.IdentityModel.Protocols;

namespace VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

internal sealed class OpenAiOAuthDocuments(HttpClient http) : IDocumentRetriever
{
    public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host != "auth.openai.com"
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("oauth.metadata_address_invalid");
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await SendBoundedAsync(http, request, cancel);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancel);
    }

    internal static async Task<HttpResponseMessage> SendBoundedAsync(HttpClient http, HttpRequestMessage request, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        try
        {
            if (response.Content.Headers.ContentLength > 65_536) throw new JsonException("oauth.response_limit");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[4096];
            int count;
            while ((count = await stream.ReadAsync(chunk, deadline.Token)) != 0)
            {
                if (buffer.Length + count > 65_536) throw new JsonException("oauth.response_limit");
                buffer.Write(chunk, 0, count);
            }
            response.Content.Dispose();
            response.Content = new ByteArrayContent(buffer.ToArray());
            return response;
        }
        catch { response.Dispose(); throw; }
    }
}
