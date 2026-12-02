using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>Определяет интенсивность движения в кадре.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<MotionLevel>))]
public enum MotionLevel
{
    /// <summary>Интенсивность не подтверждена.</summary>
    Unknown,
    /// <summary>Низкая интенсивность движения.</summary>
    Low,
    /// <summary>Средняя интенсивность движения.</summary>
    Medium,
    /// <summary>Высокая интенсивность движения.</summary>
    High
}

/// <summary>Определяет характер экспозиции изображения.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<ExposureStyle>))]
public enum ExposureStyle
{
    /// <summary>Характер экспозиции не подтверждён.</summary>
    Unknown,
    /// <summary>Преимущественно тёмное изображение.</summary>
    Dark,
    /// <summary>Сбалансированная экспозиция.</summary>
    Balanced,
    /// <summary>Преимущественно светлое изображение.</summary>
    Bright
}

/// <summary>Определяет ограниченный характер цветовой палитры.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<PaletteStyle>))]
public enum PaletteStyle
{
    /// <summary>Палитра не подтверждена.</summary>
    Unknown,
    /// <summary>Нейтральная палитра.</summary>
    Neutral,
    /// <summary>Тёплая палитра.</summary>
    Warm,
    /// <summary>Холодная палитра.</summary>
    Cool,
    /// <summary>Насыщенная палитра.</summary>
    Vibrant,
    /// <summary>Приглушённая палитра.</summary>
    Muted
}

/// <summary>Определяет архетип первого визуального hook без переноса содержимого эталона.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<VisualHookKind>))]
public enum VisualHookKind
{
    /// <summary>Архетип не подтверждён.</summary>
    Unknown,
    /// <summary>Товар раскрывается в первом плане.</summary>
    ProductReveal,
    /// <summary>Первый план показывает демонстрацию.</summary>
    Demonstration,
    /// <summary>Первый план показывает результат.</summary>
    ResultFirst,
    /// <summary>Первый план строится вокруг говорящего человека.</summary>
    TalkingHead,
    /// <summary>Первый план строится вокруг текста.</summary>
    TextLed
}

/// <summary>Определяет безопасное расположение субтитров.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionLayout>))]
public enum CaptionLayout
{
    /// <summary>Расположение не подтверждено.</summary>
    Unknown,
    /// <summary>Субтитры отсутствуют.</summary>
    None,
    /// <summary>Субтитры расположены в нижней трети кадра.</summary>
    LowerThird,
    /// <summary>Субтитры расположены по центру кадра.</summary>
    Center,
    /// <summary>Субтитры используют расширенную область кадра.</summary>
    FullFrame
}

/// <summary>Определяет поддерживаемый вид перехода.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<TransitionKind>))]
public enum TransitionKind
{
    /// <summary>Вид перехода не подтверждён.</summary>
    Unknown,
    /// <summary>Жёсткая склейка.</summary>
    Cut,
    /// <summary>Плавное растворение.</summary>
    Dissolve,
    /// <summary>Переход через затемнение или осветление.</summary>
    Fade,
    /// <summary>Линейное вытеснение кадра.</summary>
    Wipe
}

/// <summary>
/// Представляет категориальный признак с уверенностью анализатора.
/// </summary>
/// <typeparam name="TCategory">Тип закрытой категории; значение <c>Unknown</c> означает отсутствие подтверждённой характеристики.</typeparam>
public sealed record StyleCategory<TCategory> where TCategory : struct, Enum
{
    /// <summary>Получает категорию признака.</summary>
    public TCategory Value { get; }

    /// <summary>Получает уверенность анализатора как долю от <c>0</c> до <c>1</c> включительно.</summary>
    public decimal ConfidenceFraction { get; }

    /// <summary>
    /// Создаёт проверенный категориальный признак.
    /// </summary>
    /// <param name="value">Определённое значение закрытой категории.</param>
    /// <param name="confidenceFraction">Уверенность анализатора как доля от <c>0</c> до <c>1</c> включительно.</param>
    public StyleCategory(TCategory value, decimal confidenceFraction)
    {
        if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
        if (confidenceFraction is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(confidenceFraction));

        Value = value;
        ConfidenceFraction = confidenceFraction;
    }
}

internal sealed class StrictStringEnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string? text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (text is null
            || !Enum.GetNames<TEnum>().Contains(text, StringComparer.Ordinal)
            || !Enum.TryParse(text, ignoreCase: false, out TEnum value)
            || !Enum.IsDefined(value))
            throw new JsonException($"Expected a defined {typeof(TEnum).Name} string value.");

        return value;
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
