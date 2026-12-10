using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт локальный эталон для структурного анализа монтажного стиля.</summary>
/// <param name="FilePath">Абсолютный путь к проверенному локальному видео; <see langword="null" /> недопустим.</param>
public sealed record ReferenceStyleStructureRequest(string FilePath);

/// <summary>Представляет типизированный итог структурного анализа эталона.</summary>
public abstract record ReferenceStyleStructureResult
{
    private ReferenceStyleStructureResult()
    {
    }

    /// <summary>Представляет успешно завершённый структурный анализ.</summary>
    /// <param name="Analysis">Owned-измерения эталона; <see langword="null" /> недопустимы.</param>
    public sealed record Succeeded(ReferenceStyleAnalysis Analysis) : ReferenceStyleStructureResult;

    /// <summary>Представляет ожидаемую ошибку адаптера.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Исходное диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : ReferenceStyleStructureResult;

    /// <summary>Представляет анализ, остановленный отменой или общим лимитом времени.</summary>
    /// <param name="ErrorCode">Стабильный код остановки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение; <see langword="null" /> недопустим.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : ReferenceStyleStructureResult;
}

/// <summary>Извлекает разрешённую структуру монтажного стиля без раскрытия MCP DTO.</summary>
public interface IReferenceStyleStructureAnalyzer
{
    /// <summary>Анализирует локальный эталон в пределах настроенного общего срока.</summary>
    /// <param name="request">Проверенный локальный запрос; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Типизированный успешный, ошибочный или остановленный результат.</returns>
    Task<ReferenceStyleStructureResult> AnalyzeAsync(
        ReferenceStyleStructureRequest request,
        CancellationToken cancellationToken);
}
