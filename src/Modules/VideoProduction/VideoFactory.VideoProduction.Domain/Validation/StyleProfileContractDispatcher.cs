using System.Text.Json;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Domain.Validation;

/// <summary>Описывает типизированный результат чтения versioned style-profile contract.</summary>
public abstract record StyleProfileContractResult
{
    /// <summary>Контракт успешно проверен и восстановлен.</summary>
    /// <param name="Profile">Проверенный профиль; не <see langword="null" />.</param>
    public sealed record Accepted(StyleProfile Profile) : StyleProfileContractResult;

    /// <summary>Контракт известной версии не прошёл проверку.</summary>
    /// <param name="Code">Стабильный код ошибки.</param>
    /// <param name="Message">Безопасное диагностическое сообщение.</param>
    public sealed record Invalid(string Code, string Message) : StyleProfileContractResult;

    /// <summary>Версия контракта не поддерживается.</summary>
    /// <param name="Version">Полученная целочисленная версия.</param>
    public sealed record UnsupportedVersion(int Version) : StyleProfileContractResult;
}

/// <summary>Выбирает и проверяет JSON-контракт StyleProfile V1–V4.</summary>
public static class StyleProfileContractDispatcher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    /// <summary>Читает профиль известной версии без подстановки значений по умолчанию.</summary>
    /// <param name="json">JSON-документ; <see langword="null" /> недопустим.</param>
    /// <returns>Проверенный профиль либо типизированный ожидаемый отказ.</returns>
    public static StyleProfileContractResult Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("schemaVersion", out JsonElement versionElement)
                || !versionElement.TryGetInt32(out int version))
                return Invalid("style_profile.schema_version_required", "Style profile schemaVersion must be an integer.");
            if (version is not (StyleProfile.LegacySchemaVersion or StyleProfile.RecipeSchemaVersion or StyleProfile.ReferenceSchemaVersion or StyleProfile.CurrentSchemaVersion))
                return new StyleProfileContractResult.UnsupportedVersion(version);
            bool hasEditingRecipe = document.RootElement.TryGetProperty("editingRecipe", out _);
            bool hasReferenceAnalysis = document.RootElement.TryGetProperty("referenceAnalysis", out _);
            if (version == StyleProfile.LegacySchemaVersion && hasEditingRecipe
                || version == StyleProfile.RecipeSchemaVersion && !hasEditingRecipe
                || version >= StyleProfile.ReferenceSchemaVersion && hasEditingRecipe)
                return Invalid("style_profile.contract_invalid", "Editing recipe does not match the style profile schema version.");
            if (version >= StyleProfile.ReferenceSchemaVersion && !hasReferenceAnalysis
                || version < StyleProfile.ReferenceSchemaVersion && hasReferenceAnalysis)
                return Invalid("style_profile.contract_invalid", "Reference analysis does not match the style profile schema version.");
            if (version != StyleProfile.CurrentSchemaVersion && document.RootElement.TryGetProperty("captionAppearance", out _))
                return Invalid("style_profile.contract_invalid", "Caption appearance requires V4.");

            StyleProfile? profile = JsonSerializer.Deserialize<StyleProfile>(json, JsonOptions);
            return profile is null
                ? Invalid("style_profile.contract_invalid", "Style profile JSON cannot be null.")
                : new StyleProfileContractResult.Accepted(profile);
        }
        catch (Exception exception) when (IsRecipeHashMismatch(exception))
        {
            return Invalid("style_profile.recipe_hash_mismatch", "Editing recipe hash does not match its content.");
        }
        catch (JsonException exception)
        {
            return Invalid("style_profile.contract_invalid", exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Invalid("style_profile.contract_invalid", exception.Message);
        }
    }

    private static bool IsRecipeHashMismatch(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains("Editing recipe hash does not match", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static StyleProfileContractResult.Invalid Invalid(string code, string message) => new(code, message);
}
