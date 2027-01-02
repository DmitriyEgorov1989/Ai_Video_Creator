namespace VideoFactory.VideoProduction.Application.Ai;

/// <summary>Состояние локальной сессии; не раскрывает токены или персональные данные аккаунта.</summary>
public enum ChatGptSessionState
{
    /// <summary>Действующая сессия отсутствует; необходим браузерный вход.</summary>
    LoginRequired,
    /// <summary>Проверенная сессия доступна.</summary>
    Connected,
    /// <summary>Обновление временно недоступно; сохранённая в памяти сессия допускает следующую ограниченную попытку.</summary>
    TemporarilyUnavailable
}

/// <summary>Безопасное состояние сессии.</summary>
/// <param name="State">Текущее состояние авторизации.</param>
/// <param name="ExpiresAtUtc">Срок действия access token; null при отсутствии сессии.</param>
/// <param name="ErrorCode">Безопасный код последнего отказа; null при отсутствии отказа.</param>
public sealed record ChatGptSessionStatus(ChatGptSessionState State, DateTimeOffset? ExpiresAtUtc = null, string? ErrorCode = null);

/// <summary>Начатая попытка входа; URI содержит одноразовые параметры и не предназначен для журналов.</summary>
/// <param name="AttemptId">Идентификатор попытки; Guid.Empty при отказе.</param>
/// <param name="AuthorizationUri">Адрес для системного браузера; null при отказе.</param>
/// <param name="ErrorCode">Безопасный код отказа; null при успехе.</param>
public sealed record ChatGptLoginStart(Guid AttemptId, Uri? AuthorizationUri, string? ErrorCode = null)
{
    /// <summary>Исключает параметры авторизации из диагностического представления.</summary>
    public override string ToString() => $"ChatGptLoginStart {{ ErrorCode = {ErrorCode} }}";
}

/// <summary>Источник действующего токена для доверенного адаптера; значения запрещено журналировать.</summary>
public interface IChatGptAccessTokenSource
{
    /// <summary>Возвращает токен только проверенной сессии; null означает необходимость входа или временную недоступность обновления.</summary>
    Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken);
}

/// <summary>Привязывает ожидание доверенного исполнителя к регистрации локального владельца. Не предоставляется через пользовательские команды.</summary>
public interface IChatGptAuthenticationRecovery
{
    /// <summary>Сохраняет ожидаемую попытку после подтверждённого отказа Codex; false означает устаревшую или неподходящую попытку. operation не допускает null.</summary>
    Task<bool> TrackWaitAsync(AiOperationReference operation, CancellationToken cancellationToken);
}

/// <summary>Управление единственной сессией владельца приложения без передачи токенов в пользовательские команды.</summary>
public interface IChatGptAuthorization : IChatGptAccessTokenSource
{
    /// <summary>Возвращает состояние без обновления токена и сетевого запроса.</summary>
    Task<ChatGptSessionStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Начинает вход после запуска loopback-listener; redirectUri не допускает null.</summary>
    Task<ChatGptLoginStart> BeginLoginAsync(Uri redirectUri, CancellationToken cancellationToken);

    /// <summary>Однократно завершает попытку после браузерной проверки; callbackQuery не допускает null и не журналируется.</summary>
    Task<ChatGptSessionStatus> CompleteLoginAsync(Guid attemptId, string callbackQuery, CancellationToken cancellationToken);

    /// <summary>Очищает активную локальную сессию и попытку входа. Серверный отзыв не подтверждается этим действием.</summary>
    Task<ChatGptSessionStatus> LogoutAsync(CancellationToken cancellationToken);
}
