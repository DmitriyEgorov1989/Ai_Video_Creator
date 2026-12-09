using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>Определяет поддерживаемый переход между планами recipe.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<RecipeTransitionKind>))]
public enum RecipeTransitionKind
{
    /// <summary>Жёсткая склейка.</summary>
    Cut,
    /// <summary>Плавное растворение.</summary>
    Dissolve,
    /// <summary>Переход через затемнение или осветление.</summary>
    Fade,
    /// <summary>Линейное вытеснение кадра.</summary>
    Wipe
}

/// <summary>Определяет категорию насыщенности начертания субтитров.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionWeight>))]
public enum CaptionWeight
{
    /// <summary>Обычное начертание.</summary>
    Regular,
    /// <summary>Среднее начертание.</summary>
    Medium,
    /// <summary>Полужирное начертание.</summary>
    Bold
}

/// <summary>Определяет поддерживаемую рамку субтитров.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionBorder>))]
public enum CaptionBorder
{
    /// <summary>Рамка отсутствует.</summary>
    None,
    /// <summary>Тонкая обводка.</summary>
    Outline,
    /// <summary>Тень.</summary>
    Shadow
}

/// <summary>Определяет регистр субтитров.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionCasing>))]
public enum CaptionCasing
{
    /// <summary>Сохраняется исходный регистр речи.</summary>
    AsSpoken,
    /// <summary>Используются прописные буквы.</summary>
    Uppercase
}

/// <summary>Определяет поддерживаемую анимацию субтитров.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionAnimationKind>))]
public enum CaptionAnimationKind
{
    /// <summary>Анимация отсутствует.</summary>
    None,
    /// <summary>Плавное появление.</summary>
    Fade,
    /// <summary>Последовательное появление слов.</summary>
    WordByWord
}

/// <summary>Определяет обработку первого плана без переноса содержимого эталона.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<HookTreatment>))]
public enum HookTreatment
{
    /// <summary>Первый план раскрывает товар.</summary>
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

/// <summary>Определяет поддерживаемый эффект recipe.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<RecipeEffectKind>))]
public enum RecipeEffectKind
{
    /// <summary>Дополнительный эффект отсутствует.</summary>
    None,
    /// <summary>Поверх видео используются графические элементы.</summary>
    Overlay
}

/// <summary>Описывает нормализованный интервал одного плана.</summary>
public sealed record RecipeShot
{
    /// <summary>Получает начало интервала как долю длительности от <c>0</c> до <c>1</c>.</summary>
    public decimal StartFraction { get; }

    /// <summary>Получает конец интервала как долю длительности от <c>0</c> до <c>1</c>.</summary>
    public decimal EndFraction { get; }

    /// <summary>Создаёт нормализованный интервал плана.</summary>
    /// <param name="startFraction">Начало от <c>0</c> до <c>1</c>.</param>
    /// <param name="endFraction">Конец от <c>0</c> до <c>1</c>, строго больше начала.</param>
    public RecipeShot(decimal startFraction, decimal endFraction)
    {
        ValidateFraction(startFraction, nameof(startFraction));
        ValidateFraction(endFraction, nameof(endFraction));
        if (startFraction >= endFraction) throw new ArgumentOutOfRangeException(nameof(endFraction));
        StartFraction = startFraction;
        EndFraction = endFraction;
    }

    private static void ValidateFraction(decimal value, string parameterName)
    {
        if (value is < 0m or > 1m) throw new ArgumentOutOfRangeException(parameterName);
    }
}

/// <summary>Описывает переход на внутренней границе планов.</summary>
/// <param name="BoundaryIndex">Индекс следующего плана, начиная с <c>1</c>.</param>
/// <param name="Kind">Поддерживаемый вид перехода.</param>
/// <param name="DurationFrames">Положительная длительность перехода в кадрах.</param>
public sealed record RecipeTransition(int BoundaryIndex, RecipeTransitionKind Kind, int DurationFrames)
{
    /// <summary>Получает индекс следующего плана, начиная с <c>1</c>.</summary>
    public int BoundaryIndex { get; } = BoundaryIndex > 0
        ? BoundaryIndex
        : throw new ArgumentOutOfRangeException(nameof(BoundaryIndex));

    /// <summary>Получает поддерживаемый вид перехода.</summary>
    public RecipeTransitionKind Kind { get; } = Enum.IsDefined(Kind)
        ? Kind
        : throw new ArgumentOutOfRangeException(nameof(Kind));

    /// <summary>Получает положительную длительность перехода в кадрах.</summary>
    public int DurationFrames { get; } = DurationFrames > 0
        ? DurationFrames
        : throw new ArgumentOutOfRangeException(nameof(DurationFrames));
}

/// <summary>Описывает измеренное представление субтитров.</summary>
public sealed record CaptionRecipe
{
    /// <summary>Получает левую координату bounding box как долю ширины.</summary>
    public decimal LeftFraction { get; }
    /// <summary>Получает верхнюю координату bounding box как долю высоты.</summary>
    public decimal TopFraction { get; }
    /// <summary>Получает ширину bounding box как долю ширины.</summary>
    public decimal WidthFraction { get; }
    /// <summary>Получает высоту bounding box как долю высоты.</summary>
    public decimal HeightFraction { get; }
    /// <summary>Получает размер шрифта как долю высоты кадра.</summary>
    public decimal FontSizeHeightFraction { get; }
    /// <summary>Получает категорию насыщенности начертания.</summary>
    public CaptionWeight Weight { get; }
    /// <summary>Получает цвет текста в формате <c>#RRGGBB</c>.</summary>
    public string ForegroundRgb { get; }
    /// <summary>Получает цвет фона в формате <c>#RRGGBB</c>.</summary>
    public string BackgroundRgb { get; }
    /// <summary>Получает непрозрачность фона от <c>0</c> до <c>1</c>.</summary>
    public decimal BackgroundOpacityFraction { get; }
    /// <summary>Получает категорию рамки.</summary>
    public CaptionBorder Border { get; }
    /// <summary>Получает категорию регистра.</summary>
    public CaptionCasing Casing { get; }
    /// <summary>Получает категорию анимации.</summary>
    public CaptionAnimationKind Animation { get; }
    /// <summary>Получает положительное максимальное число строк.</summary>
    public int MaximumLines { get; }

    /// <summary>Создаёт проверенное представление субтитров.</summary>
    /// <param name="leftFraction">Левая координата от <c>0</c> до <c>1</c>.</param>
    /// <param name="topFraction">Верхняя координата от <c>0</c> до <c>1</c>.</param>
    /// <param name="widthFraction">Положительная ширина до <c>1</c>.</param>
    /// <param name="heightFraction">Положительная высота до <c>1</c>.</param>
    /// <param name="fontSizeHeightFraction">Положительный размер шрифта до <c>1</c>.</param>
    /// <param name="weight">Категория насыщенности начертания.</param>
    /// <param name="foregroundRgb">Цвет текста <c>#RRGGBB</c>; <see langword="null" /> недопустим.</param>
    /// <param name="backgroundRgb">Цвет фона <c>#RRGGBB</c>; <see langword="null" /> недопустим.</param>
    /// <param name="backgroundOpacityFraction">Непрозрачность фона от <c>0</c> до <c>1</c>.</param>
    /// <param name="border">Категория рамки.</param>
    /// <param name="casing">Категория регистра.</param>
    /// <param name="animation">Категория анимации.</param>
    /// <param name="maximumLines">Положительное максимальное число строк.</param>
    public CaptionRecipe(
        decimal leftFraction,
        decimal topFraction,
        decimal widthFraction,
        decimal heightFraction,
        decimal fontSizeHeightFraction,
        CaptionWeight weight,
        string foregroundRgb,
        string backgroundRgb,
        decimal backgroundOpacityFraction,
        CaptionBorder border,
        CaptionCasing casing,
        CaptionAnimationKind animation,
        int maximumLines)
    {
        ValidateFraction(leftFraction, nameof(leftFraction), allowZero: true);
        ValidateFraction(topFraction, nameof(topFraction), allowZero: true);
        ValidateFraction(widthFraction, nameof(widthFraction), allowZero: false);
        ValidateFraction(heightFraction, nameof(heightFraction), allowZero: false);
        ValidateFraction(fontSizeHeightFraction, nameof(fontSizeHeightFraction), allowZero: false);
        ValidateFraction(backgroundOpacityFraction, nameof(backgroundOpacityFraction), allowZero: true);
        if (leftFraction + widthFraction > 1m) throw new ArgumentOutOfRangeException(nameof(widthFraction));
        if (topFraction + heightFraction > 1m) throw new ArgumentOutOfRangeException(nameof(heightFraction));
        if (!Enum.IsDefined(weight)) throw new ArgumentOutOfRangeException(nameof(weight));
        if (!Enum.IsDefined(border)) throw new ArgumentOutOfRangeException(nameof(border));
        if (!Enum.IsDefined(casing)) throw new ArgumentOutOfRangeException(nameof(casing));
        if (!Enum.IsDefined(animation)) throw new ArgumentOutOfRangeException(nameof(animation));
        ValidateRgb(foregroundRgb, nameof(foregroundRgb));
        ValidateRgb(backgroundRgb, nameof(backgroundRgb));
        if (maximumLines <= 0) throw new ArgumentOutOfRangeException(nameof(maximumLines));

        LeftFraction = leftFraction;
        TopFraction = topFraction;
        WidthFraction = widthFraction;
        HeightFraction = heightFraction;
        FontSizeHeightFraction = fontSizeHeightFraction;
        Weight = weight;
        ForegroundRgb = foregroundRgb;
        BackgroundRgb = backgroundRgb;
        BackgroundOpacityFraction = backgroundOpacityFraction;
        Border = border;
        Casing = casing;
        Animation = animation;
        MaximumLines = maximumLines;
    }

    internal static void ValidateRgb(string? value, string parameterName)
    {
        if (value is null || value.Length != 7 || value[0] != '#'
            || value.Skip(1).Any(character => character is not (>= '0' and <= '9')
                and not (>= 'A' and <= 'F')))
            throw new ArgumentException("RGB color must use uppercase #RRGGBB format.", parameterName);
    }

    private static void ValidateFraction(decimal value, string parameterName, bool allowZero)
    {
        if (value > 1m || value < 0m || !allowZero && value == 0m)
            throw new ArgumentOutOfRangeException(parameterName);
    }
}

/// <summary>Описывает закрытую палитру recipe.</summary>
public sealed record PaletteRecipe
{
    /// <summary>Получает цвет фона в формате <c>#RRGGBB</c>.</summary>
    public string BackgroundRgb { get; }
    /// <summary>Получает цвет текста в формате <c>#RRGGBB</c>.</summary>
    public string TextRgb { get; }
    /// <summary>Получает акцентный цвет в формате <c>#RRGGBB</c>.</summary>
    public string AccentRgb { get; }

    /// <summary>Создаёт проверенную палитру.</summary>
    /// <param name="backgroundRgb">Цвет фона; <see langword="null" /> недопустим.</param>
    /// <param name="textRgb">Цвет текста; <see langword="null" /> недопустим.</param>
    /// <param name="accentRgb">Акцентный цвет; <see langword="null" /> недопустим.</param>
    public PaletteRecipe(string backgroundRgb, string textRgb, string accentRgb)
    {
        CaptionRecipe.ValidateRgb(backgroundRgb, nameof(backgroundRgb));
        CaptionRecipe.ValidateRgb(textRgb, nameof(textRgb));
        CaptionRecipe.ValidateRgb(accentRgb, nameof(accentRgb));
        BackgroundRgb = backgroundRgb;
        TextRgb = textRgb;
        AccentRgb = accentRgb;
    }
}

/// <summary>Описывает обработку hook в первом плане.</summary>
/// <param name="Treatment">Поддерживаемая категория обработки.</param>
/// <param name="DurationFrames">Положительная длительность обработки в кадрах.</param>
public sealed record HookRecipe(HookTreatment Treatment, int DurationFrames)
{
    /// <summary>Получает поддерживаемую категорию обработки.</summary>
    public HookTreatment Treatment { get; } = Enum.IsDefined(Treatment)
        ? Treatment
        : throw new ArgumentOutOfRangeException(nameof(Treatment));

    /// <summary>Получает положительную длительность обработки в кадрах.</summary>
    public int DurationFrames { get; } = DurationFrames > 0
        ? DurationFrames
        : throw new ArgumentOutOfRangeException(nameof(DurationFrames));
}

/// <summary>Описывает поддерживаемый эффект и его плотность.</summary>
/// <param name="Kind">Категория эффекта.</param>
/// <param name="DensityFraction">Плотность эффекта от <c>0</c> до <c>1</c>.</param>
public sealed record RecipeEffect(RecipeEffectKind Kind, decimal DensityFraction)
{
    /// <summary>Получает категорию эффекта.</summary>
    public RecipeEffectKind Kind { get; } = Enum.IsDefined(Kind)
        ? Kind
        : throw new ArgumentOutOfRangeException(nameof(Kind));

    /// <summary>Получает плотность эффекта от <c>0</c> до <c>1</c>.</summary>
    public decimal DensityFraction { get; } = DensityFraction is >= 0m and <= 1m
        ? DensityFraction
        : throw new ArgumentOutOfRangeException(nameof(DensityFraction));
}

/// <summary>Представляет неизменяемую структурную recipe эталонного монтажа.</summary>
public sealed record EditingRecipe
{
    /// <summary>Получает непрерывную последовательность нормализованных планов.</summary>
    public ImmutableArray<RecipeShot> Shots { get; }
    /// <summary>Получает переходы для всех внутренних границ.</summary>
    public ImmutableArray<RecipeTransition> Transitions { get; }
    /// <summary>Получает измеренное представление субтитров.</summary>
    public CaptionRecipe Captions { get; }
    /// <summary>Получает измеренную палитру.</summary>
    public PaletteRecipe Palette { get; }
    /// <summary>Получает измеренную обработку hook.</summary>
    public HookRecipe Hook { get; }
    /// <summary>Получает поддерживаемые эффекты.</summary>
    public ImmutableArray<RecipeEffect> Effects { get; }
    /// <summary>Получает непустое происхождение измерений.</summary>
    public ImmutableArray<StyleProfileProvenance> Provenance { get; }
    /// <summary>Получает детерминированный SHA-256 recipe в lowercase hex.</summary>
    public string RecipeHash { get; }

    /// <summary>Создаёт recipe и вычисляет её детерминированный hash.</summary>
    /// <param name="shots">Непустая последовательность планов; элементы не могут быть <see langword="null" />.</param>
    /// <param name="transitions">Переход для каждой внутренней границы; элементы не могут быть <see langword="null" />.</param>
    /// <param name="captions">Представление субтитров; <see langword="null" /> недопустим.</param>
    /// <param name="palette">Палитра; <see langword="null" /> недопустим.</param>
    /// <param name="hook">Обработка hook; <see langword="null" /> недопустим.</param>
    /// <param name="effects">Последовательность эффектов без элементов <see langword="null" />.</param>
    /// <param name="provenance">Непустое происхождение измерений без элементов <see langword="null" />.</param>
    public static EditingRecipe Create(
        IEnumerable<RecipeShot> shots,
        IEnumerable<RecipeTransition> transitions,
        CaptionRecipe captions,
        PaletteRecipe palette,
        HookRecipe hook,
        IEnumerable<RecipeEffect> effects,
        IEnumerable<StyleProfileProvenance> provenance) =>
        new(shots, transitions, captions, palette, hook, effects, provenance, recipeHash: null);

    /// <summary>Восстанавливает recipe из JSON и проверяет переданный hash.</summary>
    /// <param name="shots">Непустая последовательность планов; элементы не могут быть <see langword="null" />.</param>
    /// <param name="transitions">Переход для каждой внутренней границы; элементы не могут быть <see langword="null" />.</param>
    /// <param name="captions">Представление субтитров; <see langword="null" /> недопустим.</param>
    /// <param name="palette">Палитра; <see langword="null" /> недопустим.</param>
    /// <param name="hook">Обработка hook; <see langword="null" /> недопустим.</param>
    /// <param name="effects">Последовательность эффектов без элементов <see langword="null" />.</param>
    /// <param name="provenance">Непустое происхождение измерений без элементов <see langword="null" />.</param>
    /// <param name="recipeHash">Ожидаемый SHA-256 содержимого recipe; <see langword="null" /> недопустим.</param>
    [JsonConstructor]
    public EditingRecipe(
        ImmutableArray<RecipeShot> shots,
        ImmutableArray<RecipeTransition> transitions,
        CaptionRecipe captions,
        PaletteRecipe palette,
        HookRecipe hook,
        ImmutableArray<RecipeEffect> effects,
        ImmutableArray<StyleProfileProvenance> provenance,
        string recipeHash)
        : this(
            (IEnumerable<RecipeShot>)shots,
            (IEnumerable<RecipeTransition>)transitions,
            captions,
            palette,
            hook,
            (IEnumerable<RecipeEffect>)effects,
            (IEnumerable<StyleProfileProvenance>)provenance,
            recipeHash)
    {
        ArgumentNullException.ThrowIfNull(recipeHash);
    }

    private EditingRecipe(
        IEnumerable<RecipeShot> shots,
        IEnumerable<RecipeTransition> transitions,
        CaptionRecipe captions,
        PaletteRecipe palette,
        HookRecipe hook,
        IEnumerable<RecipeEffect> effects,
        IEnumerable<StyleProfileProvenance> provenance,
        string? recipeHash)
    {
        ArgumentNullException.ThrowIfNull(shots);
        ArgumentNullException.ThrowIfNull(transitions);
        ArgumentNullException.ThrowIfNull(captions);
        ArgumentNullException.ThrowIfNull(palette);
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(effects);
        ArgumentNullException.ThrowIfNull(provenance);
        Shots = shots.ToImmutableArray();
        Transitions = transitions.ToImmutableArray();
        Effects = effects.ToImmutableArray();
        Provenance = provenance.ToImmutableArray();
        if (Shots.IsDefaultOrEmpty || Shots.Any(item => item is null))
            throw new ArgumentException("At least one non-null shot is required.", nameof(shots));
        if (Transitions.Any(item => item is null))
            throw new ArgumentException("Transitions cannot contain null.", nameof(transitions));
        if (Effects.Any(item => item is null))
            throw new ArgumentException("Effects cannot contain null.", nameof(effects));
        if (Provenance.IsDefaultOrEmpty || Provenance.Any(item => item is null))
            throw new ArgumentException("At least one non-null provenance entry is required.", nameof(provenance));
        ValidateStructure(Shots, Transitions);
        Captions = captions;
        Palette = palette;
        Hook = hook;
        string computedHash = ComputeHash();
        if (recipeHash is not null && !string.Equals(recipeHash, computedHash, StringComparison.Ordinal))
            throw new ArgumentException("Editing recipe hash does not match its content.", nameof(recipeHash));
        RecipeHash = computedHash;
    }

    private static void ValidateStructure(
        ImmutableArray<RecipeShot> shots,
        ImmutableArray<RecipeTransition> transitions)
    {
        if (shots[0].StartFraction != 0m || shots[^1].EndFraction != 1m)
            throw new ArgumentException("Shots must span normalized time from 0 through 1.", nameof(shots));
        for (int index = 1; index < shots.Length; index++)
        {
            if (shots[index - 1].EndFraction != shots[index].StartFraction)
                throw new ArgumentException("Shots must be contiguous.", nameof(shots));
        }
        if (transitions.Length != shots.Length - 1
            || transitions.Select(item => item.BoundaryIndex).Distinct().Count() != transitions.Length
            || transitions.Any(item => item.BoundaryIndex >= shots.Length)
            || !transitions.Select(item => item.BoundaryIndex).Order().SequenceEqual(Enumerable.Range(1, shots.Length - 1)))
            throw new ArgumentException("Each internal shot boundary must have exactly one transition.", nameof(transitions));
    }

    private string ComputeHash()
    {
        using MemoryStream payload = new();
        using (Utf8JsonWriter writer = new(payload))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("shots");
            writer.WriteStartArray();
            foreach (RecipeShot shot in Shots)
            {
                writer.WriteStartObject();
                WriteDecimal(writer, "startFraction", shot.StartFraction);
                WriteDecimal(writer, "endFraction", shot.EndFraction);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("transitions");
            writer.WriteStartArray();
            foreach (RecipeTransition transition in Transitions.OrderBy(item => item.BoundaryIndex))
            {
                writer.WriteStartObject();
                writer.WriteNumber("boundaryIndex", transition.BoundaryIndex);
                writer.WriteString("kind", transition.Kind.ToString());
                writer.WriteNumber("durationFrames", transition.DurationFrames);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            WriteCaptions(writer);
            writer.WritePropertyName("palette");
            writer.WriteStartObject();
            writer.WriteString("backgroundRgb", Palette.BackgroundRgb);
            writer.WriteString("textRgb", Palette.TextRgb);
            writer.WriteString("accentRgb", Palette.AccentRgb);
            writer.WriteEndObject();
            writer.WritePropertyName("hook");
            writer.WriteStartObject();
            writer.WriteString("treatment", Hook.Treatment.ToString());
            writer.WriteNumber("durationFrames", Hook.DurationFrames);
            writer.WriteEndObject();
            writer.WritePropertyName("effects");
            writer.WriteStartArray();
            foreach (RecipeEffect effect in Effects)
            {
                writer.WriteStartObject();
                writer.WriteString("kind", effect.Kind.ToString());
                WriteDecimal(writer, "densityFraction", effect.DensityFraction);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("provenance");
            writer.WriteStartArray();
            foreach (StyleProfileProvenance item in Provenance
                         .OrderBy(item => item.AnalyzerId, StringComparer.Ordinal)
                         .ThenBy(item => item.AnalyzerVersion, StringComparer.Ordinal)
                         .ThenBy(item => item.ReferenceSha256, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("analyzerId", item.AnalyzerId);
                writer.WriteString("analyzerVersion", item.AnalyzerVersion);
                writer.WriteString("referenceSha256", item.ReferenceSha256);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(payload.ToArray()));
    }

    private void WriteCaptions(Utf8JsonWriter writer)
    {
        writer.WritePropertyName("captions");
        writer.WriteStartObject();
        WriteDecimal(writer, "leftFraction", Captions.LeftFraction);
        WriteDecimal(writer, "topFraction", Captions.TopFraction);
        WriteDecimal(writer, "widthFraction", Captions.WidthFraction);
        WriteDecimal(writer, "heightFraction", Captions.HeightFraction);
        WriteDecimal(writer, "fontSizeHeightFraction", Captions.FontSizeHeightFraction);
        writer.WriteString("weight", Captions.Weight.ToString());
        writer.WriteString("foregroundRgb", Captions.ForegroundRgb);
        writer.WriteString("backgroundRgb", Captions.BackgroundRgb);
        WriteDecimal(writer, "backgroundOpacityFraction", Captions.BackgroundOpacityFraction);
        writer.WriteString("border", Captions.Border.ToString());
        writer.WriteString("casing", Captions.Casing.ToString());
        writer.WriteString("animation", Captions.Animation.ToString());
        writer.WriteNumber("maximumLines", Captions.MaximumLines);
        writer.WriteEndObject();
    }

    private static void WriteDecimal(Utf8JsonWriter writer, string propertyName, decimal value)
    {
        writer.WritePropertyName(propertyName);
        writer.WriteRawValue(value.ToString("G29", CultureInfo.InvariantCulture));
    }
}
