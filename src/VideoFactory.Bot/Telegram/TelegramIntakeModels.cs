namespace VideoFactory.Bot.Telegram;

/// <summary>
/// Нормализованное входное событие Telegram без зависимости application-кода от SDK.
/// </summary>
public sealed record TelegramUpdate(
    long UserId,
    long ChatId,
    string? Text,
    TelegramMediaInput? Media)
{
    /// <summary>Идентификатор Telegram update или сообщения, если адаптер его предоставляет.</summary>
    public long UpdateId { get; init; }
}

/// <summary>Нормализованное нажатие inline-кнопки.</summary>
public sealed record TelegramCallbackQuery(
    long UserId,
    long ChatId,
    string Data);

/// <summary>Результат маршрутизации callback без привязки к конкретному сценарию.</summary>
public enum TelegramCallbackResult
{
    /// <summary>Действие применено или уже находилось в требуемом состоянии.</summary>
    Applied,

    /// <summary>Действие устарело или не распознано.</summary>
    Stale,

    /// <summary>Действие запрещено пользователю.</summary>
    Forbidden
}

/// <summary>Адаптер обработки Telegram callback.</summary>
public interface ITelegramCallbackHandler
{
    /// <summary>Маршрутизирует callback и возвращает нейтральный результат.</summary>
    Task<TelegramCallbackResult> HandleAsync(
        TelegramCallbackQuery query,
        CancellationToken cancellationToken);
}

/// <summary>
/// Описание видеофайла, заявленное Telegram до скачивания.
/// </summary>
public sealed record TelegramMediaInput(
    string FileId,
    string? FileUniqueId,
    long? SizeBytes,
    string? MimeType,
    string? FileName);

/// <summary>
/// Описание локально сохранённого Telegram-файла.
/// </summary>
public sealed record TelegramDownloadedFile(
    string RelativePath,
    string Sha256,
    long SizeBytes,
    long DurationMicroseconds = 1);

/// <summary>Скачивает Telegram-файл в локальное хранилище.</summary>
public interface ITelegramFileDownloader
{
    /// <summary>Сохраняет и проверяет файл; возвращает успех либо ожидаемый отказ, никогда не <see langword="null"/>.</summary>
    Task<TelegramDownloadResult> DownloadAsync(
        TelegramMediaInput input,
        string relativePath,
        long reservedBytes,
        Func<long, CancellationToken, Task<long?>> tryExpandReservation,
        CancellationToken cancellationToken);
}

/// <summary>Типизированный результат загрузки без исключений для ожидаемых отказов.</summary>
public abstract record TelegramDownloadResult
{
    /// <summary>Успешно проверенный локальный файл; <paramref name="File"/> не <see langword="null"/>.</summary>
    public sealed record Succeeded(TelegramDownloadedFile File) : TelegramDownloadResult;

    /// <summary>Отказ с безопасным кодом и сообщением; значения не <see langword="null"/>.</summary>
    public sealed record Rejected(string Code, string Message) : TelegramDownloadResult;
}

/// <summary>Кнопка inline-клавиатуры.</summary>
/// <param name="Text">Отображаемый текст; не <see langword="null"/>.</param>
/// <param name="CallbackData">Данные callback; не <see langword="null"/>.</param>
public sealed record TelegramInlineButton(string Text, string CallbackData);

/// <summary>Нейтральное описание ответа без зависимости от Telegram SDK.</summary>
/// <param name="Text">Текст сообщения; не <see langword="null"/>.</param>
/// <param name="ReplyKeyboard">Строки постоянной клавиатуры или <see langword="null"/>.</param>
/// <param name="InlineKeyboard">Строки inline-клавиатуры или <see langword="null"/>.</param>
public sealed record TelegramReply(
    string Text,
    IReadOnlyList<IReadOnlyList<string>>? ReplyKeyboard = null,
    IReadOnlyList<IReadOnlyList<TelegramInlineButton>>? InlineKeyboard = null);

/// <summary>Отправляет пользователю типизированный ответ.</summary>
public interface ITelegramResponder
{
    /// <summary>Отправляет сообщение в чат.</summary>
    Task SendTextAsync(long chatId, string text, CancellationToken cancellationToken);

    /// <summary>Отправляет сообщение с необязательной клавиатурой.</summary>
    Task SendAsync(long chatId, TelegramReply reply, CancellationToken cancellationToken) =>
        SendTextAsync(chatId, reply.Text, cancellationToken);
}
