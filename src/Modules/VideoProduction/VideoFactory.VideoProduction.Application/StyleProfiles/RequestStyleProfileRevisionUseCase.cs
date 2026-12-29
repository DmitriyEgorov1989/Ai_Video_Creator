using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Ставит создание новой ревизии в существующую устойчивую очередь анализа профилей.</summary>
/// <param name="store">Хранилище сессий и ревизий; не <see langword="null"/>.</param>
public sealed class RequestStyleProfileRevisionUseCase(IStyleProfileStore store)
{
    private readonly IStyleProfileStore profileStore = store ?? throw new ArgumentNullException(nameof(store));
    /// <summary>Начинает сессию обновления без вызова платного анализа.</summary>
    /// <param name="sessionId">Идентификатор операции для безопасного повтора.</param>
    /// <param name="ownerId">Положительный идентификатор владельца.</param>
    /// <param name="chatId">Чат уведомлений; ноль недопустим.</param>
    /// <param name="baseRevision">Существующая ревизия владельца.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Созданная/существующая сессия или отказ; <see langword="null"/> не возвращается.</returns>
    public Task<StartStyleProfileIntakeResult> ExecuteAsync(Guid sessionId, long ownerId, long chatId,
        StyleProfileRevisionId baseRevision, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sessionId == Guid.Empty || ownerId <= 0 || chatId == 0 || baseRevision.IsEmpty)
            return Task.FromResult<StartStyleProfileIntakeResult>(new StartStyleProfileIntakeResult.Rejected(
                "style_profile.revision_invalid", "Revision intake identifiers are invalid."));
        return profileStore.StartRevisionIntakeAsync(sessionId, ownerId, chatId, baseRevision, cancellationToken);
    }
}
