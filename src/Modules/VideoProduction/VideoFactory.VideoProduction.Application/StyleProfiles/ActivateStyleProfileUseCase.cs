using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт запрос на активацию опубликованной ревизии профиля.</summary>
/// <param name="TelegramUserId">Положительный идентификатор владельца Telegram.</param>
/// <param name="RevisionId">Непустой идентификатор ревизии.</param>
public sealed record ActivateStyleProfileCommand(
    long TelegramUserId,
    StyleProfileRevisionId RevisionId);

/// <summary>Определяет причину отклонения некорректного запроса активации.</summary>
public enum ActivateStyleProfileErrorCode
{
    /// <summary>Идентификатор Telegram-пользователя не является положительным.</summary>
    InvalidTelegramUserId,

    /// <summary>Идентификатор ревизии пуст.</summary>
    InvalidRevisionId
}

/// <summary>Представляет ожидаемый результат активации профиля.</summary>
public abstract record ActivateStyleProfileResult
{
    /// <summary>Активная ревизия изменена.</summary>
    /// <param name="Selection">Созданный активный выбор; <see langword="null"/> недопустим.</param>
    public sealed record Applied(ActiveStyleProfileSelection Selection) : ActivateStyleProfileResult;

    /// <summary>Требуемая ревизия уже активна.</summary>
    /// <param name="Selection">Существующий активный выбор; <see langword="null"/> недопустим.</param>
    public sealed record AlreadyApplied(ActiveStyleProfileSelection Selection) : ActivateStyleProfileResult;

    /// <summary>Ревизия отсутствует или принадлежит другому пользователю.</summary>
    public sealed record RevisionNotFound : ActivateStyleProfileResult;

    /// <summary>Запрос не прошёл локальную проверку.</summary>
    /// <param name="ErrorCode">Типизированная причина отклонения.</param>
    public sealed record Invalid(ActivateStyleProfileErrorCode ErrorCode) : ActivateStyleProfileResult;

    /// <summary>Хранилище ожидаемо отклонило запрос.</summary>
    /// <param name="Code">Стабильный код отказа; <see langword="null"/> недопустим.</param>
    /// <param name="Message">Безопасное сообщение; <see langword="null"/> недопустимо.</param>
    public sealed record Rejected(string Code, string Message) : ActivateStyleProfileResult;
}

/// <summary>Активирует конкретную опубликованную ревизию профиля.</summary>
public sealed class ActivateStyleProfileUseCase
{
    private readonly IStyleProfileStore store;

    /// <summary>Создаёт сценарий активации профиля.</summary>
    /// <param name="store">Хранилище профилей; <see langword="null"/> недопустимо.</param>
    public ActivateStyleProfileUseCase(IStyleProfileStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Проверяет идентификаторы и активирует ревизию.</summary>
    /// <param name="command">Запрос активации; <see langword="null"/> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены операции.</param>
    /// <returns>Типизированный результат активации.</returns>
    public async Task<ActivateStyleProfileResult> ExecuteAsync(
        ActivateStyleProfileCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TelegramUserId <= 0)
        {
            return new ActivateStyleProfileResult.Invalid(ActivateStyleProfileErrorCode.InvalidTelegramUserId);
        }

        if (command.RevisionId.IsEmpty)
        {
            return new ActivateStyleProfileResult.Invalid(ActivateStyleProfileErrorCode.InvalidRevisionId);
        }

        SetActiveStyleProfileResult result = await store.SetActiveAsync(
            command.TelegramUserId,
            command.RevisionId,
            cancellationToken);

        return result switch
        {
            SetActiveStyleProfileResult.Applied { Selection: not null } applied =>
                new ActivateStyleProfileResult.Applied(applied.Selection),
            SetActiveStyleProfileResult.AlreadyApplied { Selection: not null } existing =>
                new ActivateStyleProfileResult.AlreadyApplied(existing.Selection),
            SetActiveStyleProfileResult.RevisionNotFound => new ActivateStyleProfileResult.RevisionNotFound(),
            SetActiveStyleProfileResult.Rejected rejected =>
                new ActivateStyleProfileResult.Rejected(rejected.Code, rejected.Message),
            _ => new ActivateStyleProfileResult.Rejected(
                "style_profile.invalid_store_result",
                "The profile store returned an invalid activation result.")
        };
    }
}
