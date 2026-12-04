namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт запрос активного профиля пользователя.</summary>
/// <param name="TelegramUserId">Положительный идентификатор владельца Telegram.</param>
public sealed record GetActiveStyleProfileQuery(long TelegramUserId);

/// <summary>Представляет ожидаемый результат чтения активного профиля.</summary>
public abstract record GetActiveStyleProfileResult
{
    /// <summary>Активный выбор успешно прочитан.</summary>
    /// <param name="Selection">Активный выбор или <see langword="null"/>, если профиль не выбран.</param>
    public sealed record Succeeded(ActiveStyleProfileSelection? Selection) : GetActiveStyleProfileResult;

    /// <summary>Идентификатор Telegram-пользователя не является положительным.</summary>
    public sealed record InvalidTelegramUserId : GetActiveStyleProfileResult;
}

/// <summary>Возвращает активную ревизию профиля пользователя.</summary>
public sealed class GetActiveStyleProfileUseCase
{
    private readonly IStyleProfileStore store;

    /// <summary>Создаёт сценарий чтения активного профиля.</summary>
    /// <param name="store">Хранилище профилей; <see langword="null"/> недопустимо.</param>
    public GetActiveStyleProfileUseCase(IStyleProfileStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Проверяет владельца и возвращает его активный выбор.</summary>
    /// <param name="query">Запрос активного профиля; <see langword="null"/> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены операции.</param>
    /// <returns>Активный выбор либо типизированный отказ валидации.</returns>
    public async Task<GetActiveStyleProfileResult> ExecuteAsync(
        GetActiveStyleProfileQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.TelegramUserId <= 0)
        {
            return new GetActiveStyleProfileResult.InvalidTelegramUserId();
        }

        ActiveStyleProfileSelection? selection = await store.GetActiveAsync(
            query.TelegramUserId,
            cancellationToken);
        return new GetActiveStyleProfileResult.Succeeded(selection);
    }
}
