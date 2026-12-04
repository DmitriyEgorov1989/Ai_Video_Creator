namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт запрос списка опубликованных профилей пользователя.</summary>
/// <param name="TelegramUserId">Положительный идентификатор владельца Telegram.</param>
public sealed record ListStyleProfilesQuery(long TelegramUserId);

/// <summary>Представляет ожидаемый результат чтения библиотеки профилей.</summary>
public abstract record ListStyleProfilesResult
{
    /// <summary>Библиотека успешно прочитана.</summary>
    /// <param name="Profiles">Профили в порядке, заданном хранилищем; <see langword="null"/> недопустимы.</param>
    public sealed record Succeeded(IReadOnlyList<StyleProfileLibraryItem> Profiles) : ListStyleProfilesResult;

    /// <summary>Идентификатор Telegram-пользователя не является положительным.</summary>
    public sealed record InvalidTelegramUserId : ListStyleProfilesResult;
}

/// <summary>Возвращает опубликованные профили пользователя.</summary>
public sealed class ListStyleProfilesUseCase
{
    private readonly IStyleProfileStore store;

    /// <summary>Создаёт сценарий чтения библиотеки профилей.</summary>
    /// <param name="store">Хранилище профилей; <see langword="null"/> недопустимо.</param>
    public ListStyleProfilesUseCase(IStyleProfileStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Проверяет владельца и возвращает его опубликованные профили.</summary>
    /// <param name="query">Запрос списка; <see langword="null"/> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены операции.</param>
    /// <returns>Список профилей либо типизированный отказ валидации.</returns>
    public async Task<ListStyleProfilesResult> ExecuteAsync(
        ListStyleProfilesQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.TelegramUserId <= 0)
        {
            return new ListStyleProfilesResult.InvalidTelegramUserId();
        }

        IReadOnlyList<StyleProfileLibraryItem> profiles = await store.ListLibraryAsync(
            query.TelegramUserId,
            cancellationToken);
        return new ListStyleProfilesResult.Succeeded(profiles);
    }
}
