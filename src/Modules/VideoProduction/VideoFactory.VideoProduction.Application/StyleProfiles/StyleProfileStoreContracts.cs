using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Определяет устойчивое состояние добавления пользовательского профиля.</summary>
public enum StyleProfileIntakeStatus
{
    /// <summary>Ожидается имя профиля.</summary>
    AwaitingName,

    /// <summary>Имя принято, ожидается эталонное видео.</summary>
    AwaitingReferenceVideo,

    /// <summary>Эталон зарегистрирован и анализируется.</summary>
    Analyzing,

    /// <summary>Ревизия опубликована.</summary>
    Completed,

    /// <summary>Анализ завершился ожидаемой ошибкой.</summary>
    Failed,

    /// <summary>Добавление отменено пользователем.</summary>
    Cancelled
}

/// <summary>Описывает именованный профиль Telegram-пользователя.</summary>
/// <param name="Id">Непустой идентификатор профиля.</param>
/// <param name="TelegramUserId">Положительный идентификатор владельца.</param>
/// <param name="Name">Каноническое отображаемое имя.</param>
/// <param name="NormalizedName">Нормализованное имя для проверки уникальности.</param>
/// <param name="CreatedAt">Момент создания в UTC.</param>
public sealed record StoredStyleProfile(
    StyleProfileId Id,
    long TelegramUserId,
    string Name,
    string NormalizedName,
    DateTimeOffset CreatedAt);

/// <summary>Описывает опубликованный профиль, доступный для выбора в пользовательской библиотеке.</summary>
/// <param name="ProfileId">Идентификатор именованного профиля.</param>
/// <param name="RevisionId">Идентификатор последней опубликованной неизменяемой ревизии.</param>
/// <param name="Name">Каноническое отображаемое имя; не <see langword="null"/>.</param>
public sealed record StyleProfileLibraryItem(
    StyleProfileId ProfileId,
    StyleProfileRevisionId RevisionId,
    string Name);

/// <summary>Описывает опубликованную неизменяемую ревизию профиля.</summary>
/// <param name="Profile">Проверенный профиль; <see langword="null"/> недопустим.</param>
/// <param name="ReferenceArtifactId">Идентификатор эталонного видео.</param>
/// <param name="AnalysisArtifactId">Идентификатор результата анализа.</param>
/// <param name="CreatedAt">Момент публикации в UTC.</param>
public sealed record StoredStyleProfileRevision(
    StyleProfile Profile,
    ArtifactId ReferenceArtifactId,
    ArtifactId AnalysisArtifactId,
    DateTimeOffset CreatedAt);

/// <summary>Описывает активную конкретную ревизию пользователя.</summary>
/// <param name="TelegramUserId">Положительный Telegram user ID.</param>
/// <param name="ProfileId">Идентификатор выбранного профиля.</param>
/// <param name="RevisionId">Идентификатор выбранной неизменяемой ревизии.</param>
/// <param name="SelectedAt">Момент выбора в UTC.</param>
public sealed record ActiveStyleProfileSelection(
    long TelegramUserId,
    StyleProfileId ProfileId,
    StyleProfileRevisionId RevisionId,
    DateTimeOffset SelectedAt);

/// <summary>Описывает устойчивую сессию добавления профиля.</summary>
/// <param name="SessionId">Непустой идентификатор сессии.</param>
/// <param name="TelegramUserId">Положительный идентификатор владельца.</param>
/// <param name="TelegramChatId">Ненулевой идентификатор чата; групповой chat ID может быть отрицательным.</param>
/// <param name="Status">Текущее состояние.</param>
/// <param name="Name">Каноническое имя или <see langword="null"/> до его ввода.</param>
/// <param name="NormalizedName">Нормализованное имя или <see langword="null"/> до его ввода.</param>
/// <param name="ReferenceArtifactId">Эталон или <see langword="null"/> до начала анализа.</param>
/// <param name="AnalysisArtifactId">Анализ или <see langword="null"/> до успешной публикации.</param>
/// <param name="CompletedProfileId">Профиль или <see langword="null"/> до успешной публикации.</param>
/// <param name="CompletedRevisionId">Ревизия или <see langword="null"/> до успешной публикации.</param>
/// <param name="ErrorCode">Код ошибки только для состояния <c>Failed</c>; иначе <see langword="null"/>.</param>
/// <param name="ErrorMessage">Безопасное сообщение только для состояния <c>Failed</c>; иначе <see langword="null"/>.</param>
/// <param name="CreatedAt">Момент создания в UTC.</param>
/// <param name="UpdatedAt">Момент последнего изменения в UTC.</param>
public sealed record StyleProfileIntakeSession(
    Guid SessionId,
    long TelegramUserId,
    long TelegramChatId,
    StyleProfileIntakeStatus Status,
    string? Name,
    string? NormalizedName,
    ArtifactId? ReferenceArtifactId,
    ArtifactId? AnalysisArtifactId,
    StyleProfileId? CompletedProfileId,
    StyleProfileRevisionId? CompletedRevisionId,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Базовая ревизия обновляемого шаблона или <see langword="null"/> при создании нового профиля.</summary>
    public StyleProfileRevisionId? BaseRevisionId { get; init; }
}

/// <summary>Результат начала добавления профиля.</summary>
public abstract record StartStyleProfileIntakeResult
{
    /// <summary>Создана новая сессия.</summary>
    /// <param name="Session">Созданная сессия.</param>
    public sealed record Started(StyleProfileIntakeSession Session) : StartStyleProfileIntakeResult;

    /// <summary>Идемпотентно найдена сессия с тем же идентификатором.</summary>
    /// <param name="Session">Существующая сессия.</param>
    public sealed record Existing(StyleProfileIntakeSession Session) : StartStyleProfileIntakeResult;

    /// <summary>У пользователя уже есть другая незавершённая сессия.</summary>
    /// <param name="Current">Текущая незавершённая сессия.</param>
    public sealed record Conflict(StyleProfileIntakeSession Current) : StartStyleProfileIntakeResult;

    /// <summary>Запрос ожидаемо отклонён.</summary>
    /// <param name="Code">Стабильный код отказа.</param>
    /// <param name="Message">Безопасное сообщение.</param>
    public sealed record Rejected(string Code, string Message) : StartStyleProfileIntakeResult;
}

/// <summary>Результат изменения сессии добавления профиля.</summary>
public abstract record StyleProfileIntakeUpdateResult
{
    /// <summary>Состояние изменено.</summary>
    /// <param name="Session">Актуальная сессия.</param>
    public sealed record Updated(StyleProfileIntakeSession Session) : StyleProfileIntakeUpdateResult;

    /// <summary>Идемпотентно найдено уже применённое состояние.</summary>
    /// <param name="Session">Актуальная сессия.</param>
    public sealed record AlreadyApplied(StyleProfileIntakeSession Session) : StyleProfileIntakeUpdateResult;

    /// <summary>Имя уже занято профилем этого пользователя.</summary>
    /// <param name="ExistingProfileId">Идентификатор существующего профиля.</param>
    public sealed record DuplicateName(StyleProfileId ExistingProfileId) : StyleProfileIntakeUpdateResult;

    /// <summary>Переход не соответствует текущему состоянию.</summary>
    /// <param name="Current">Текущая сессия.</param>
    public sealed record Conflict(StyleProfileIntakeSession Current) : StyleProfileIntakeUpdateResult;

    /// <summary>Сессия не найдена или принадлежит другому пользователю.</summary>
    public sealed record NotFound : StyleProfileIntakeUpdateResult;

    /// <summary>Запрос ожидаемо отклонён.</summary>
    /// <param name="Code">Стабильный код отказа.</param>
    /// <param name="Message">Безопасное сообщение.</param>
    public sealed record Rejected(string Code, string Message) : StyleProfileIntakeUpdateResult;
}

/// <summary>Результат атомарной публикации ревизии.</summary>
public abstract record PublishStyleProfileRevisionResult
{
    /// <summary>Ревизия опубликована и выбрана.</summary>
    /// <param name="Profile">Созданный именованный профиль.</param>
    /// <param name="Revision">Созданная ревизия.</param>
    /// <param name="Selection">Созданный активный выбор.</param>
    public sealed record Created(
        StoredStyleProfile Profile,
        StoredStyleProfileRevision Revision,
        ActiveStyleProfileSelection Selection) : PublishStyleProfileRevisionResult;

    /// <summary>Идемпотентно найдена та же публикация.</summary>
    /// <param name="Profile">Существующий именованный профиль.</param>
    /// <param name="Revision">Существующая ревизия.</param>
    /// <param name="Selection">Актуальный активный выбор.</param>
    public sealed record Existing(
        StoredStyleProfile Profile,
        StoredStyleProfileRevision Revision,
        ActiveStyleProfileSelection Selection) : PublishStyleProfileRevisionResult;

    /// <summary>Нормализованное имя уже занято.</summary>
    /// <param name="ExistingProfileId">Идентификатор существующего профиля.</param>
    public sealed record DuplicateName(StyleProfileId ExistingProfileId) : PublishStyleProfileRevisionResult;

    /// <summary>Публикация не соответствует текущему состоянию.</summary>
    /// <param name="Current">Текущая сессия.</param>
    public sealed record Conflict(StyleProfileIntakeSession Current) : PublishStyleProfileRevisionResult;

    /// <summary>Сессия не найдена или принадлежит другому пользователю.</summary>
    public sealed record NotFound : PublishStyleProfileRevisionResult;

    /// <summary>Публикация ожидаемо отклонена.</summary>
    /// <param name="Code">Стабильный код отказа.</param>
    /// <param name="Message">Безопасное сообщение.</param>
    public sealed record Rejected(string Code, string Message) : PublishStyleProfileRevisionResult;
}

/// <summary>Результат изменения активной ревизии.</summary>
public abstract record SetActiveStyleProfileResult
{
    /// <summary>Выбор изменён.</summary>
    /// <param name="Selection">Новый выбор или <see langword="null"/>, если профиль отключён.</param>
    public sealed record Applied(ActiveStyleProfileSelection? Selection) : SetActiveStyleProfileResult;

    /// <summary>Требуемый выбор уже установлен.</summary>
    /// <param name="Selection">Текущий выбор или <see langword="null"/>, если профиль отключён.</param>
    public sealed record AlreadyApplied(ActiveStyleProfileSelection? Selection) : SetActiveStyleProfileResult;

    /// <summary>Ревизия отсутствует или принадлежит другому пользователю.</summary>
    public sealed record RevisionNotFound : SetActiveStyleProfileResult;

    /// <summary>Запрос ожидаемо отклонён.</summary>
    /// <param name="Code">Стабильный код отказа.</param>
    /// <param name="Message">Безопасное сообщение.</param>
    public sealed record Rejected(string Code, string Message) : SetActiveStyleProfileResult;
}

/// <summary>Сохраняет профили, их ревизии, активный выбор и intake независимо от Telegram SDK.</summary>
public interface IStyleProfileStore
{
    /// <summary>Атомарно публикует подтверждённое владельцем оформление без постановки облачного анализа в очередь.</summary>
    /// <param name="sessionId">Идентификатор операции для безопасного повтора.</param>
    /// <param name="telegramUserId">Владелец базовой ревизии.</param>
    /// <param name="baseRevisionId">Неизменяемая базовая ревизия.</param>
    /// <param name="profile">Новая ревизия с подтверждением; null недопустим.</param>
    /// <param name="analysisArtifactId">Зарегистрированный артефакт новой ревизии.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Результат атомарной публикации; null не возвращается.</returns>
    Task<PublishStyleProfileRevisionResult> PublishOwnerApprovedAsync(Guid sessionId, long telegramUserId,
        StyleProfileRevisionId baseRevisionId, StyleProfile profile, ArtifactId analysisArtifactId, CancellationToken cancellationToken) =>
        Task.FromResult<PublishStyleProfileRevisionResult>(new PublishStyleProfileRevisionResult.Rejected(
            "style_profile.approval_unsupported", "Owner approval publication is not supported."));
    /// <summary>Начинает идемпотентную сессию новой ревизии по существующему эталону владельца.</summary>
    /// <param name="sessionId">Идентификатор операции, сохраняемый при повторе.</param>
    /// <param name="telegramUserId">Владелец профиля.</param>
    /// <param name="telegramChatId">Чат для уведомления.</param>
    /// <param name="baseRevisionId">Неизменяемая базовая ревизия.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Созданная/существующая сессия или отказ; <see langword="null"/> не возвращается.</returns>
    Task<StartStyleProfileIntakeResult> StartRevisionIntakeAsync(Guid sessionId, long telegramUserId,
        long telegramChatId, StyleProfileRevisionId baseRevisionId, CancellationToken cancellationToken) =>
        Task.FromResult<StartStyleProfileIntakeResult>(new StartStyleProfileIntakeResult.Rejected("style_profile.revision_unsupported", "Revision intake is not supported."));
    /// <summary>Возвращает именованные профили пользователя в порядке создания.</summary>
    Task<IReadOnlyList<StoredStyleProfile>> ListProfilesAsync(
        long telegramUserId,
        CancellationToken cancellationToken);

    /// <summary>Возвращает последние опубликованные ревизии профилей пользователя в порядке создания профилей.</summary>
    Task<IReadOnlyList<StyleProfileLibraryItem>> ListLibraryAsync(
        long telegramUserId,
        CancellationToken cancellationToken);

    /// <summary>Начинает или восстанавливает добавление профиля.</summary>
    Task<StartStyleProfileIntakeResult> StartIntakeAsync(
        Guid sessionId,
        long telegramUserId,
        long telegramChatId,
        CancellationToken cancellationToken);

    /// <summary>Нормализует имя и переводит сессию к ожиданию эталона.</summary>
    Task<StyleProfileIntakeUpdateResult> SetIntakeNameAsync(
        Guid sessionId,
        long telegramUserId,
        string name,
        CancellationToken cancellationToken);

    /// <summary>Связывает эталон и переводит сессию к анализу.</summary>
    Task<StyleProfileIntakeUpdateResult> AttachReferenceAsync(
        Guid sessionId,
        long telegramUserId,
        ArtifactId referenceArtifactId,
        CancellationToken cancellationToken);

    /// <summary>Атомарно публикует и выбирает конкретную ревизию.</summary>
    Task<PublishStyleProfileRevisionResult> PublishAsync(
        Guid sessionId,
        long telegramUserId,
        StyleProfile profile,
        ArtifactId analysisArtifactId,
        CancellationToken cancellationToken);

    /// <summary>Помечает выполняющийся анализ ожидаемо ошибочным.</summary>
    Task<StyleProfileIntakeUpdateResult> FailIntakeAsync(
        Guid sessionId,
        long telegramUserId,
        string errorCode,
        string errorMessage,
        CancellationToken cancellationToken);

    /// <summary>Идемпотентно отменяет незавершённую сессию.</summary>
    Task<StyleProfileIntakeUpdateResult> CancelIntakeAsync(
        Guid sessionId,
        long telegramUserId,
        CancellationToken cancellationToken);

    /// <summary>Возвращает незавершённую сессию или <see langword="null"/>, если её нет.</summary>
    Task<StyleProfileIntakeSession?> GetOpenIntakeAsync(
        long telegramUserId,
        CancellationToken cancellationToken);

    /// <summary>Возвращает все незавершённые сессии для восстановления.</summary>
    Task<IReadOnlyList<StyleProfileIntakeSession>> ListRecoverableIntakesAsync(
        CancellationToken cancellationToken);

    /// <summary>Возвращает ревизию пользователя или <see langword="null"/>, если она отсутствует.</summary>
    Task<StoredStyleProfileRevision?> GetRevisionAsync(
        long telegramUserId,
        StyleProfileRevisionId revisionId,
        CancellationToken cancellationToken);

    /// <summary>Возвращает активный выбор или <see langword="null"/>, если профиль отключён.</summary>
    Task<ActiveStyleProfileSelection?> GetActiveAsync(
        long telegramUserId,
        CancellationToken cancellationToken);

    /// <summary>Выбирает ревизию; <see langword="null"/> отключает активный профиль.</summary>
    Task<SetActiveStyleProfileResult> SetActiveAsync(
        long telegramUserId,
        StyleProfileRevisionId? revisionId,
        CancellationToken cancellationToken);
}
