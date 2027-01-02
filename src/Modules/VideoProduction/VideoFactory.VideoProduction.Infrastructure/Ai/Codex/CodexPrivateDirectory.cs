using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

/// <summary>Закрытый локальный каталог регистрации и управляющего канала; не является хранилищем токенов.</summary>
public static class CodexPrivateDirectory
{
    /// <summary>Создаёт каталог с доступом владельца; path не допускает null. Символические ссылки запрещены.</summary>
    public static void Ensure(string path)
    {
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("codex.registration_directory_link");
        if (OperatingSystem.IsWindows())
        {
            var security = new DirectorySecurity();
            var owner = WindowsIdentity.GetCurrent().User!;
            security.SetOwner(owner);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var directory = new DirectoryInfo(path);
            if (!directory.Exists) directory.Create(security);
            else directory.SetAccessControl(security);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}

/// <summary>Метаданные проверенной регистрации; ClientId и Subject равны null до первого успешного входа.</summary>
internal sealed record ChatGptRegistration(string HostId, string? ClientId = null, string? Subject = null, ChatGptRecoveryWait[]? Waits = null);

/// <summary>Ожидание доверенного исполнителя; null для ClientId и Subject означает ожидание первичной регистрации этого локального владельца.</summary>
internal sealed record ChatGptRecoveryWait(string Key, int AttemptNumber, string? ClientId, string? Subject);

internal sealed class ChatGptRegistrationFile(string directory)
{
    private string PathName => Path.Combine(directory, "registration.json");

    public async Task<ChatGptRegistration> LoadAsync(CancellationToken token)
    {
        CodexPrivateDirectory.Ensure(directory);
        if (!File.Exists(PathName))
        {
            var created = new ChatGptRegistration("urn:uuid:" + Guid.NewGuid().ToString("D"));
            await SaveAsync(created, token);
            return created;
        }
        if ((File.GetAttributes(PathName) & FileAttributes.ReparsePoint) != 0 || new FileInfo(PathName).Length > 65_536)
            throw new IOException("codex.registration_invalid");
        await using var stream = File.OpenRead(PathName);
        var saved = await JsonSerializer.DeserializeAsync<ChatGptRegistration>(stream, cancellationToken: token);
        if (saved is null || !saved.HostId.StartsWith("urn:uuid:", StringComparison.Ordinal)
            || !Guid.TryParse(saved.HostId[9..], out _) || (saved.ClientId is null) != (saved.Subject is null)
            || saved.ClientId is not null && (!saved.ClientId.StartsWith("oaiapp_", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(saved.Subject))
            || saved.Waits is { Length: > 128 }
            || saved.Waits?.Any(wait => wait.Key.Length != 64 || !wait.Key.All(Uri.IsHexDigit) || wait.AttemptNumber < 1
                || (wait.ClientId is null) != (wait.Subject is null)) == true)
            throw new IOException("codex.registration_invalid");
        return saved;
    }

    public async Task SaveAsync(ChatGptRegistration registration, CancellationToken token)
    {
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporary, options))
                await JsonSerializer.SerializeAsync(stream, registration, cancellationToken: token);
            File.Move(temporary, PathName, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
