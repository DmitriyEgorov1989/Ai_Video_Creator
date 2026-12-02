using System.Text.Json.Serialization;
using System.Text.Json;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>
/// Представляет типизированный идентификатор пользовательского профиля монтажа.
/// </summary>
[JsonConverter(typeof(StyleProfileIdJsonConverter))]
public readonly record struct StyleProfileId
{
    /// <summary>Получает значение идентификатора.</summary>
    public Guid Value { get; }

    /// <summary>Получает признак отсутствующего значения у структуры по умолчанию.</summary>
    public bool IsEmpty => Value == Guid.Empty;

    /// <summary>
    /// Создаёт идентификатор профиля монтажа.
    /// </summary>
    /// <param name="value">Непустое значение идентификатора.</param>
    [JsonConstructor]
    public StyleProfileId(Guid value)
    {
        if (value == Guid.Empty) throw new ArgumentException("Style profile ID cannot be empty.", nameof(value));
        Value = value;
    }

    /// <summary>Создаёт новый уникальный идентификатор профиля.</summary>
    /// <returns>Новый непустой идентификатор.</returns>
    public static StyleProfileId New() => new(Guid.NewGuid());

    /// <summary>Возвращает значение идентификатора без дефисов.</summary>
    /// <returns>Строковое представление в формате <c>N</c>.</returns>
    public override string ToString() => Value.ToString("N");
}

/// <summary>
/// Представляет типизированный идентификатор неизменяемой ревизии профиля монтажа.
/// </summary>
[JsonConverter(typeof(StyleProfileRevisionIdJsonConverter))]
public readonly record struct StyleProfileRevisionId
{
    /// <summary>Получает значение идентификатора.</summary>
    public Guid Value { get; }

    /// <summary>Получает признак отсутствующего значения у структуры по умолчанию.</summary>
    public bool IsEmpty => Value == Guid.Empty;

    /// <summary>
    /// Создаёт идентификатор ревизии профиля монтажа.
    /// </summary>
    /// <param name="value">Непустое значение идентификатора.</param>
    [JsonConstructor]
    public StyleProfileRevisionId(Guid value)
    {
        if (value == Guid.Empty) throw new ArgumentException("Style profile revision ID cannot be empty.", nameof(value));
        Value = value;
    }

    /// <summary>Создаёт новый уникальный идентификатор ревизии.</summary>
    /// <returns>Новый непустой идентификатор.</returns>
    public static StyleProfileRevisionId New() => new(Guid.NewGuid());

    /// <summary>Возвращает значение идентификатора без дефисов.</summary>
    /// <returns>Строковое представление в формате <c>N</c>.</returns>
    public override string ToString() => Value.ToString("N");
}

internal sealed class StyleProfileIdJsonConverter : JsonConverter<StyleProfileId>
{
    public override StyleProfileId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(ReadGuid(ref reader, "style profile ID"));

    public override void Write(Utf8JsonWriter writer, StyleProfileId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());

    internal static Guid ReadGuid(ref Utf8JsonReader reader, string description)
    {
        string? value = reader.GetString();
        if (value is null
            || value.Length != 32
            || value.All(character => character == '0')
            || value.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            || !Guid.TryParseExact(value, "N", out Guid parsed))
            throw new JsonException($"The {description} must be a non-empty GUID in N format.");
        return parsed;
    }
}

internal sealed class StyleProfileRevisionIdJsonConverter : JsonConverter<StyleProfileRevisionId>
{
    public override StyleProfileRevisionId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(StyleProfileIdJsonConverter.ReadGuid(ref reader, "style profile revision ID"));

    public override void Write(Utf8JsonWriter writer, StyleProfileRevisionId value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}
