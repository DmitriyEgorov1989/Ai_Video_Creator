using System.Text.Json.Serialization;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>
/// Определяет состояние измеренного признака монтажного стиля.
/// </summary>
[JsonConverter(typeof(StrictStringEnumConverter<StyleMetricStatus>))]
public enum StyleMetricStatus
{
    /// <summary>
    /// Значение признака подтверждено анализатором.
    /// </summary>
    Known,

    /// <summary>
    /// Анализатор не подтвердил значение признака; выдуманное значение отсутствует.
    /// </summary>
    Unknown
}

/// <summary>
/// Представляет числовое наблюдение с явным состоянием и уверенностью анализатора.
/// </summary>
public sealed record StyleMetric
{
    private const decimal MaximumJsonSafeMagnitude = 9_007_199_254_740_991m;

    /// <summary>
    /// Получает состояние наблюдения.
    /// </summary>
    public StyleMetricStatus Status { get; }

    /// <summary>
    /// Получает подтверждённое значение или <see langword="null" />, если состояние равно <see cref="StyleMetricStatus.Unknown" />.
    /// </summary>
    public decimal? Value { get; }

    /// <summary>
    /// Получает уверенность анализатора как долю от <c>0</c> до <c>1</c> включительно.
    /// </summary>
    public decimal ConfidenceFraction { get; }

    /// <summary>
    /// Создаёт проверенное числовое наблюдение.
    /// </summary>
    /// <param name="status">Состояние наблюдения.</param>
    /// <param name="value">Подтверждённое значение или <see langword="null" /> только для состояния <see cref="StyleMetricStatus.Unknown" />.</param>
    /// <param name="confidenceFraction">Уверенность анализатора как доля от <c>0</c> до <c>1</c> включительно.</param>
    [JsonConstructor]
    public StyleMetric(StyleMetricStatus status, decimal? value, decimal confidenceFraction)
    {
        if (!Enum.IsDefined(status)) throw new ArgumentOutOfRangeException(nameof(status));
        if (confidenceFraction is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(confidenceFraction));
        if (value is < -MaximumJsonSafeMagnitude or > MaximumJsonSafeMagnitude)
            throw new ArgumentOutOfRangeException(nameof(value));
        if (status == StyleMetricStatus.Known && value is null)
            throw new ArgumentException("A known metric must have a value.", nameof(value));
        if (status == StyleMetricStatus.Unknown && value is not null)
            throw new ArgumentException("An unknown metric cannot have a value.", nameof(value));

        Status = status;
        Value = value;
        ConfidenceFraction = confidenceFraction;
    }

    /// <summary>
    /// Создаёт подтверждённое числовое наблюдение.
    /// </summary>
    /// <param name="value">Измеренное значение; допустимый диапазон определяется содержащей секцией.</param>
    /// <param name="confidenceFraction">Уверенность анализатора как доля от <c>0</c> до <c>1</c> включительно.</param>
    /// <returns>Подтверждённое наблюдение.</returns>
    public static StyleMetric Known(decimal value, decimal confidenceFraction) =>
        new(StyleMetricStatus.Known, value, confidenceFraction);

    /// <summary>
    /// Создаёт наблюдение без подтверждённого значения.
    /// </summary>
    /// <param name="confidenceFraction">Уверенность анализатора как доля от <c>0</c> до <c>1</c> включительно.</param>
    /// <returns>Наблюдение со статусом <see cref="StyleMetricStatus.Unknown" /> и значением <see langword="null" />.</returns>
    public static StyleMetric Unknown(decimal confidenceFraction = 0m) =>
        new(StyleMetricStatus.Unknown, null, confidenceFraction);
}
