using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Infrastructure.Storage;

namespace VideoFactory.Bot.Tests.Acceptance;

public sealed class StyleProfileContainerTests
{
    [Fact]
    public async Task ContainerHostCreatesAndPersistsProfileWithRealLocalAnalyzers()
    {
        if (Environment.GetEnvironmentVariable("MIMIC_CONTAINER_TEST") != "1") return;
        string root = Path.Combine(Path.GetTempPath(), $"profile-container-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(60));
        using TcpListener server = new(IPAddress.Loopback, 0);
        server.Start();
        int port = ((IPEndPoint)server.LocalEndpoint).Port;
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        SubjectAlternativeNameBuilder names = new();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        string trust = Path.Combine(root, "test-ca.pem");
        await File.WriteAllTextAsync(trust, certificate.ExportCertificatePem());
        Process? host = null;
        ConcurrentQueue<string> diagnostics = new();
        Task? response = null;
        try
        {
            string video = Path.Combine(root, "reference.mp4");
            ProcessStartInfo ffmpeg = new("ffmpeg") { UseShellExecute = false };
            foreach (string argument in new[] { "-nostdin", "-v", "error", "-f", "lavfi", "-i",
                "color=c=white:s=360x640:r=30:d=3", "-f", "lavfi", "-i", "color=c=black:s=360x640:r=30:d=3",
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-filter_complex", "[0:v][1:v]concat=n=2:v=1:a=0[v]", "-map", "[v]", "-map", "2:a",
                "-t", "6", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", video })
                ffmpeg.ArgumentList.Add(argument);
            using (Process encoding = Process.Start(ffmpeg)!)
            {
                await encoding.WaitForExitAsync(deadline.Token);
                Assert.Equal(0, encoding.ExitCode);
            }
            string connection = $"Data Source={Path.Combine(root, "data", "jobs.sqlite")}";
            await new SqliteMigrationRunner(connection).InitializeAsync(deadline.Token);
            ArtifactId reference = ArtifactId.New();
            byte[] bytes = await File.ReadAllBytesAsync(video, deadline.Token);
            await new SqliteArtifactStore(connection).RegisterAsync(new ArtifactRecord(reference,
                "StyleProfileReferenceVideo", "reference.mp4", Convert.ToHexStringLower(SHA256.HashData(bytes)),
                bytes.Length, null, null, "synthetic-test"), deadline.Token);
            SqliteStyleProfileStore store = new(connection);
            Guid session = Guid.NewGuid();
            await store.StartIntakeAsync(session, 123, 123, deadline.Token);
            await store.SetIntakeNameAsync(session, 123, "Linux profile", deadline.Token);
            await store.AttachReferenceAsync(session, 123, reference, deadline.Token);

            response = RespondAsync(server, certificate, deadline.Token);
            ProcessStartInfo start = new("dotnet")
            {
                UseShellExecute = false,
                WorkingDirectory = "/opt/video-factory",
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in new[] { Environment.GetEnvironmentVariable("CONTAINER_HOST_DLL") ?? "/opt/video-factory/VideoFactory.Bot.dll",
                $"--Paths:WorkspaceRoot={root}", "--Telegram:BotToken=123456:synthetic-test",
                "--Telegram:AllowedUserId=123", "--AiApi:Provider=deepseek", "--AiApi:ApiKey=synthetic-test",
                $"--AiApi:BaseAddress=https://127.0.0.1:{port}/", "--AiApi:Model=synthetic-test",
                "--StyleProfileVision:Model=deepseek-flash", "--Logging:LogLevel:Default=Error",
                "--Logging:LogLevel:VideoFactory.Bot.Telegram.TelegramPollingService=None" })
                start.ArgumentList.Add(argument);
            start.Environment["SSL_CERT_FILE"] = trust;
            host = Process.Start(start)!;
            host.OutputDataReceived += (_, e) => { if (e.Data is not null && diagnostics.Count < 100) diagnostics.Enqueue(e.Data); };
            host.ErrorDataReceived += (_, e) => { if (e.Data is not null && diagnostics.Count < 100) diagnostics.Enqueue(e.Data); };
            host.BeginOutputReadLine();
            host.BeginErrorReadLine();
            while (!deadline.IsCancellationRequested)
            {
                var selection = await store.GetActiveAsync(123, deadline.Token);
                if (selection is not null)
                {
                    var revision = await new SqliteStyleProfileStore(connection)
                        .GetRevisionAsync(123, selection.RevisionId, deadline.Token);
                    Assert.NotNull(revision);
                    Assert.Equal(4, revision.Profile.SchemaVersion);
                    Assert.Equal(reference, revision.ReferenceArtifactId);
                    await response;
                    return;
                }
                var intake = await store.GetOpenIntakeAsync(123, deadline.Token);
                Assert.False(host.HasExited, $"Container Host exited before profile publication: {string.Join('\n', diagnostics)}");
                Assert.True(intake is not null, $"Profile intake closed without publication; response={response.Status}: {response.Exception}; {string.Join('\n', diagnostics)}");
                await Task.Delay(200, deadline.Token);
            }
            Assert.Fail("Profile was not published within 60 seconds.");
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"Profile deadline; response={response?.Status}: {response?.Exception}; {string.Join('\n', diagnostics)}");
        }
        finally
        {
            if (host is { HasExited: false }) { host.Kill(entireProcessTree: true); await host.WaitForExitAsync(); }
            host?.Dispose();
            await deadline.CancelAsync();
            server.Stop();
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task RespondAsync(TcpListener server, X509Certificate2 certificate, CancellationToken token)
    {
        using TcpClient client = await server.AcceptTcpClientAsync(token);
        await using SslStream stream = new(client.GetStream());
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
        StringBuilder headers = new();
        byte[] next = new byte[1];
        while (!headers.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await stream.ReadExactlyAsync(next, token);
            headers.Append((char)next[0]);
            Assert.True(headers.Length < 16_384);
        }
        string? lengthHeader = headers.ToString().Split("\r\n")
            .SingleOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        if (lengthHeader is not null)
        {
            int length = int.Parse(lengthHeader[15..].Trim());
            Assert.InRange(length, 1, 16_777_216);
            await stream.ReadExactlyAsync(new byte[length], token);
        }
        else
        {
            Assert.Contains("chunked", headers.ToString(), StringComparison.OrdinalIgnoreCase);
            int total = 0;
            while (true)
            {
                StringBuilder size = new();
                while (!size.ToString().EndsWith("\r\n", StringComparison.Ordinal))
                {
                    await stream.ReadExactlyAsync(next, token);
                    size.Append((char)next[0]);
                    Assert.True(size.Length < 100);
                }
                int length = Convert.ToInt32(size.ToString().Trim(), 16);
                total += length;
                Assert.InRange(total, 0, 16_777_216);
                await stream.ReadExactlyAsync(new byte[length + 2], token);
                if (length == 0) break;
            }
        }
        string content = """{"captionLayout":{"value":"LowerThird","confidence":0.9},"palette":{"value":"Warm","confidence":0.8},"transition":{"value":"Cut","confidence":0.95},"visualHook":{"value":"ProductReveal","confidence":0.75}}""";
        byte[] response = JsonSerializer.SerializeToUtf8Bytes(new
        {
            choices = new[] { new { finish_reason = "stop", message = new { role = "assistant", content } } },
            usage = new { prompt_tokens = 10, completion_tokens = 2, total_tokens = 12,
                prompt_cache_hit_tokens = 2, prompt_cache_miss_tokens = 8 }
        });
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {response.Length}\r\nConnection: close\r\n\r\n"), token);
        await stream.WriteAsync(response, token);
    }
}
