using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Application.Ai;

namespace VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

/// <summary>Локальная команда управления; отсутствующие параметры равны null. Токены и ключи AI-операций не принимаются.</summary>
/// <param name="Command">status, begin, complete или logout.</param>
/// <param name="RedirectUri">Loopback URI только для begin; иначе null.</param>
/// <param name="AttemptId">Идентификатор попытки только для complete.</param>
/// <param name="CallbackQuery">Одноразовый callback только для complete; иначе null. Не журналируется.</param>
public sealed record CodexAuthRequest(string Command, string? RedirectUri = null, Guid AttemptId = default, string? CallbackQuery = null)
{
    /// <summary>Скрывает параметры callback.</summary>
    public override string ToString() => "CodexAuthRequest";
}

/// <summary>Ответ управляющего канала без токенов; неиспользуемые поля равны null.</summary>
/// <param name="Status">Состояние сессии либо null.</param>
/// <param name="Login">Параметры запуска браузера либо null; URI не журналируется.</param>
/// <param name="ErrorCode">Безопасный код транспортного отказа либо null.</param>
public sealed record CodexAuthResponse(ChatGptSessionStatus? Status = null, ChatGptLoginStart? Login = null, string? ErrorCode = null)
{
    /// <summary>Скрывает URI авторизации.</summary>
    public override string ToString() => $"CodexAuthResponse {{ ErrorCode = {ErrorCode} }}";
}

/// <summary>Управление живущим Host через owner-only named pipe или Unix socket. Токены никогда не пересылаются.</summary>
public static class CodexAuthChannel
{
    private const int MaximumMessageBytes = 32_768;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>Обслуживает команды до отмены; directory и authorization не допускают null.</summary>
    public static async Task RunServerAsync(string directory, IChatGptAuthorization authorization, CancellationToken cancellationToken)
    {
        CodexPrivateDirectory.Ensure(directory);
        // Один процесс владеет регистрацией и refresh; lock живёт столько же, сколько сервер.
        using var owner = new FileStream(Path.Combine(directory, "runtime.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string socketPath = Path.Combine(directory, "auth.sock");
        using Socket? listener = OperatingSystem.IsWindows() ? null : new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (listener is not null)
        {
            if (File.Exists(socketPath)) File.Delete(socketPath);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(4);
        }
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await using Stream stream = await AcceptAsync(directory, listener, cancellationToken);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    var request = await ReadAsync<CodexAuthRequest>(stream, deadline.Token);
                    CodexAuthResponse response = request switch
                    {
                        { Command: "status", RedirectUri: null, CallbackQuery: null, AttemptId: var id } when id == Guid.Empty =>
                            new(Status: await authorization.GetStatusAsync(deadline.Token)),
                        { Command: "logout", RedirectUri: null, CallbackQuery: null, AttemptId: var id } when id == Guid.Empty =>
                            new(Status: await authorization.LogoutAsync(deadline.Token)),
                        { Command: "begin", CallbackQuery: null, AttemptId: var id } when id == Guid.Empty
                            && Uri.TryCreate(request.RedirectUri, UriKind.Absolute, out var redirect) =>
                            new(Login: await authorization.BeginLoginAsync(redirect, deadline.Token)),
                        { Command: "complete", RedirectUri: null, CallbackQuery: not null } =>
                            new(Status: await authorization.CompleteLoginAsync(request.AttemptId, request.CallbackQuery, deadline.Token)),
                        _ => new(ErrorCode: "oauth.command_invalid")
                    };
                    await WriteAsync(stream, response, deadline.Token);
                }
                catch (Exception exception) when (exception is IOException or JsonException or OperationCanceledException or SocketException)
                {
                    // Содержимое команд и сетевых исключений может включать callback; оно не журналируется.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally { if (listener is not null) { listener.Close(); if (File.Exists(socketPath)) File.Delete(socketPath); } }
    }

    /// <summary>Посылает одну команду; directory и request не допускают null. Внешний deadline обязателен для клиента.</summary>
    public static async Task<CodexAuthResponse> SendAsync(string directory, CodexAuthRequest request, CancellationToken cancellationToken)
    {
        await using Stream stream = await ConnectAsync(directory, cancellationToken);
        await WriteAsync(stream, request, cancellationToken);
        return await ReadAsync<CodexAuthResponse>(stream, cancellationToken);
    }

    /// <summary>Читает ограниченное сообщение из stdin или локального канала; некорректный транспорт отклоняется.</summary>
    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellationToken);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length <= 0 || length > MaximumMessageBytes) throw new IOException("oauth.message_limit");
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);
        using var json = JsonDocument.Parse(data);
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || json.RootElement.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != json.RootElement.EnumerateObject().Count())
            throw new JsonException("oauth.message_invalid");
        return json.RootElement.Deserialize<T>(JsonOptions) ?? throw new JsonException("oauth.message_invalid");
    }

    /// <summary>Записывает ограниченное сообщение без журналирования; value не допускает null.</summary>
    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (data.Length > MaximumMessageBytes) throw new IOException("oauth.message_limit");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, data.Length);
        await stream.WriteAsync(prefix, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static string PipeName(string directory) => "vf-codex-" + Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant())));

    private static async Task<Stream> AcceptAsync(string directory, Socket? listener, CancellationToken token)
    {
        if (listener is not null) return new NetworkStream(await listener.AcceptAsync(token), ownsSocket: true);
        var pipe = new NamedPipeServerStream(PipeName(directory), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.WaitForConnectionAsync(token); return pipe; }
        catch { pipe.Dispose(); throw; }
    }

    private static async Task<Stream> ConnectAsync(string directory, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", PipeName(directory), PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(token); return pipe; }
            catch { pipe.Dispose(); throw; }
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(directory, "auth.sock")), token); return new NetworkStream(socket, ownsSocket: true); }
        catch { socket.Dispose(); throw; }
    }
}
