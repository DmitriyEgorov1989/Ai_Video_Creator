namespace VideoFactory.VideoProduction.Infrastructure.StyleProfiles;

/// <summary>Ограничивает запуск закреплённого Mimic MCP server.</summary>
/// <param name="NodeExecutablePath">Абсолютный доверенный путь к <c>node.exe</c> в Windows или <c>node</c> в Linux; <see langword="null" /> недопустим.</param>
/// <param name="ServerEntryPath">Абсолютный доверенный путь к <c>dist/index.js</c>; <see langword="null" /> недопустим.</param>
/// <param name="WorkspaceRoot">Абсолютный доверенный корень рабочих каталогов; <see langword="null" /> недопустим.</param>
/// <param name="Deadline">Общий предел одной сессии, включая запуск и остановку процесса.</param>
/// <param name="ShutdownTimeout">Предел корректной остановки перед принудительным завершением дерева процессов.</param>
/// <param name="MaxOutputBytes">Максимальный размер текстового результата tool call в байтах.</param>
/// <param name="MaxConcurrentSessions">Максимальное число одновременно работающих MCP sessions.</param>
/// <param name="MaxReferenceDuration">Максимальная допустимая длительность эталона.</param>
public sealed record MimicMcpAdapterOptions(
    string NodeExecutablePath,
    string ServerEntryPath,
    string WorkspaceRoot,
    TimeSpan Deadline,
    TimeSpan ShutdownTimeout,
    int MaxOutputBytes,
    int MaxConcurrentSessions,
    TimeSpan MaxReferenceDuration)
{
    /// <summary>Максимальный суммарный размер файлов в workspace Mimic в байтах.</summary>
    public long MaxWorkspaceBytes { get; init; } = 1_073_741_824;

    /// <summary>Возраст временного каталога <c>mimic-*</c>, после которого он считается stale и удаляется перед запуском.</summary>
    public TimeSpan StaleWorkingDirectoryAge { get; init; } = TimeSpan.FromHours(24);
}
