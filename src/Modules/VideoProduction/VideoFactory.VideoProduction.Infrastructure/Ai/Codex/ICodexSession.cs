using VideoFactory.VideoProduction.Application.Ai;

namespace VideoFactory.VideoProduction.Infrastructure.Ai.Codex;

/// <summary>Граница изолированного дочернего процесса app-server; бизнес-состояние здесь не хранится.</summary>
public interface ICodexSessionFactory
{
    /// <summary>Открывает сеанс с проверенными кадрами; null означает отсутствие авторизации приложения.</summary>
    Task<ICodexSession?> OpenAsync(AiRequest request, CancellationToken cancellationToken);
}

/// <summary>Один JSONL-сеанс; освобождение останавливает процесс и удаляет временные кадры.</summary>
public interface ICodexSession : IAsyncDisposable
{
    /// <summary>Изолированный рабочий каталог; null недопустим.</summary>
    string WorkingDirectory { get; }
    /// <summary>Пути кадров в порядке запроса; имена генерирует приложение, null недопустим.</summary>
    IReadOnlyList<string> ImagePaths { get; }
    /// <summary>Передаёт одно JSON-сообщение без shell interpolation; null недопустим.</summary>
    Task SendAsync(string json, CancellationToken cancellationToken);
    /// <summary>Читает ограниченную строку JSONL; null означает завершение stdout.</summary>
    Task<string?> ReadAsync(CancellationToken cancellationToken);
}
