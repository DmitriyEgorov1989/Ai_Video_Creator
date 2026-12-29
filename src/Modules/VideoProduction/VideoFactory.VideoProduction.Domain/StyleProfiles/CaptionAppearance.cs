using System.Text.Json.Serialization;
using System.Collections.Immutable;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>Закрытый набор локально поставляемых шрифтов субтитров.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionFontPreset>))]
public enum CaptionFontPreset
{
    /// <summary>Нейтральный гротеск Inter.</summary>
    Inter,
    /// <summary>Геометрический гротеск Montserrat.</summary>
    Montserrat,
    /// <summary>Узкий гротеск Roboto Condensed.</summary>
    RobotoCondensed,
    /// <summary>Шрифт с засечками PT Serif, включая настоящее курсивное начертание.</summary>
    PTSerif
}

/// <summary>Способ выделения слов без переноса текста референса.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<CaptionHighlightKind>))]
public enum CaptionHighlightKind
{
    /// <summary>Выделение отключено.</summary>
    None,
    /// <summary>Выделяется произносимое слово по таймкодам нового исходника.</summary>
    ActiveWord
}

/// <summary>Ограниченное оформление субтитров с происхождением оценки и признаком приблизительного шрифта.</summary>
public sealed record CaptionAppearance
{
    /// <summary>Геометрия, цвета, регистр и анимация; не <see langword="null"/>.</summary>
    public CaptionRecipe Recipe { get; }
    /// <summary>Локально доступный шрифт.</summary>
    public CaptionFontPreset FontPreset { get; }
    /// <summary>Способ выделения слов.</summary>
    public CaptionHighlightKind Highlight { get; }
    /// <summary>Цвет выделения #RRGGBB; не <see langword="null"/>, игнорируется при None.</summary>
    public string HighlightRgb { get; }
    /// <summary>Толщина обводки или тени как доля высоты кадра, от 0 до 0,02.</summary>
    public decimal BorderWidthHeightFraction { get; }
    /// <summary>Уверенность оценки оформления, от 0 до 1.</summary>
    public decimal ConfidenceFraction { get; }
    /// <summary>True, если шрифт подобран по изображению, а не подтверждён владельцем.</summary>
    public bool FontIsApproximate { get; }
    /// <summary>Курсивное начертание; false означает обычное.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Italic { get; }
    /// <summary>До двух областей по нормализованному времени; default означает постоянную область recipe.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<CaptionPlacementInterval> Placements { get; }
    /// <summary>Подтверждение владельца; null означает отсутствие ручного подтверждения, независимо от уверенности модели.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptionOwnerApproval? OwnerApproval { get; }

    /// <summary>Создаёт проверенное оформление, не допускающее CSS, путей или произвольных шрифтов.</summary>
    /// <param name="recipe">Описание оформления; не <see langword="null"/>.</param>
    /// <param name="fontPreset">Шрифт из закрытого набора.</param>
    /// <param name="highlight">Способ выделения слов.</param>
    /// <param name="highlightRgb">Цвет #RRGGBB; не <see langword="null"/>.</param>
    /// <param name="borderWidthHeightFraction">Толщина относительно высоты кадра, от 0 до 0,02.</param>
    /// <param name="confidenceFraction">Уверенность от 0 до 1.</param>
    /// <param name="fontIsApproximate">Признак приблизительного подбора шрифта.</param>
    /// <param name="italic">Курсивное начертание.</param>
    /// <param name="placements">Необязательные непрерывные интервалы областей, покрывающие 0..1; default/empty означает постоянную область.</param>
    /// <param name="ownerApproval">Подтверждение проверенного пробника владельцем; null означает автоматическую оценку.</param>
    public CaptionAppearance(CaptionRecipe recipe, CaptionFontPreset fontPreset, CaptionHighlightKind highlight,
        string highlightRgb, decimal borderWidthHeightFraction, decimal confidenceFraction, bool fontIsApproximate,
        bool italic = false, ImmutableArray<CaptionPlacementInterval> placements = default, CaptionOwnerApproval? ownerApproval = null)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        if (recipe.MaximumLines is < 1 or > 2 || recipe.FontSizeHeightFraction > 0.2m)
            throw new ArgumentOutOfRangeException(nameof(recipe));
        if (!Enum.IsDefined(fontPreset)) throw new ArgumentOutOfRangeException(nameof(fontPreset));
        if (!Enum.IsDefined(highlight)) throw new ArgumentOutOfRangeException(nameof(highlight));
        CaptionRecipe.ValidateRgb(highlightRgb, nameof(highlightRgb));
        if (borderWidthHeightFraction is < 0m or > 0.02m) throw new ArgumentOutOfRangeException(nameof(borderWidthHeightFraction));
        if (confidenceFraction is < 0m or > 1m) throw new ArgumentOutOfRangeException(nameof(confidenceFraction));
        Recipe = recipe;
        FontPreset = fontPreset;
        Highlight = highlight;
        HighlightRgb = highlightRgb;
        BorderWidthHeightFraction = borderWidthHeightFraction;
        ConfidenceFraction = confidenceFraction;
        FontIsApproximate = fontIsApproximate;
        Italic = italic;
        OwnerApproval = ownerApproval;
        if (!placements.IsDefaultOrEmpty)
        {
            if (placements.Length > 2) throw new ArgumentOutOfRangeException(nameof(placements));
            decimal end = 0m;
            foreach (CaptionPlacementInterval placement in placements)
            {
                if (placement is null || placement.StartFraction != end) throw new ArgumentException("Caption placements must be contiguous.", nameof(placements));
                end = placement.EndFraction;
            }
            if (end != 1m) throw new ArgumentException("Caption placements must cover the output.", nameof(placements));
            Placements = placements;
        }
    }
}

/// <summary>Подтверждение оформления владельцем, связанное с байтами просмотренного пробника.</summary>
public sealed record CaptionOwnerApproval
{
    /// <summary>SHA-256 пробника в нижнем регистре; не null.</summary>
    public string PreviewSha256 { get; }
    /// <summary>Время регистрации подтверждения в UTC.</summary>
    public DateTimeOffset ApprovedAt { get; }
    /// <summary>Создаёт подтверждение без изменения уверенности автоматического анализа.</summary>
    /// <param name="previewSha256">64 шестнадцатеричных символа SHA-256; null недопустим.</param>
    /// <param name="approvedAt">Ненулевое время подтверждения.</param>
    public CaptionOwnerApproval(string previewSha256, DateTimeOffset approvedAt)
    {
        if (previewSha256 is null || previewSha256.Length != 64 || !previewSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Preview SHA-256 must contain 64 hexadecimal characters.", nameof(previewSha256));
        if (approvedAt == default) throw new ArgumentOutOfRangeException(nameof(approvedAt));
        PreviewSha256 = previewSha256.ToLowerInvariant();
        ApprovedAt = approvedAt.ToUniversalTime();
    }
}

/// <summary>Область субтитров на нормализованном интервале выходного ролика.</summary>
public sealed record CaptionPlacementInterval
{
    /// <summary>Начало интервала как доля длительности.</summary>
    public decimal StartFraction { get; }
    /// <summary>Исключающий конец интервала как доля длительности.</summary>
    public decimal EndFraction { get; }
    /// <summary>Левая координата как доля ширины кадра.</summary>
    public decimal LeftFraction { get; }
    /// <summary>Верхняя координата как доля высоты кадра.</summary>
    public decimal TopFraction { get; }
    /// <summary>Ширина области как доля ширины кадра.</summary>
    public decimal WidthFraction { get; }
    /// <summary>Высота области как доля высоты кадра.</summary>
    public decimal HeightFraction { get; }
    /// <summary>Создаёт положительный интервал и область внутри кадра.</summary>
    /// <param name="startFraction">Начало в 0..1.</param>
    /// <param name="endFraction">Конец в 0..1, больше начала.</param>
    /// <param name="leftFraction">Левая граница в 0..1.</param>
    /// <param name="topFraction">Верхняя граница в 0..1.</param>
    /// <param name="widthFraction">Положительная ширина в пределах кадра.</param>
    /// <param name="heightFraction">Положительная высота в пределах кадра.</param>
    public CaptionPlacementInterval(decimal startFraction, decimal endFraction, decimal leftFraction, decimal topFraction, decimal widthFraction, decimal heightFraction)
    {
        if (startFraction < 0m || endFraction > 1m || endFraction <= startFraction) throw new ArgumentOutOfRangeException(nameof(endFraction));
        if (leftFraction < 0m || topFraction < 0m || widthFraction <= 0m || heightFraction <= 0m
            || leftFraction + widthFraction > 1m || topFraction + heightFraction > 1m) throw new ArgumentOutOfRangeException(nameof(widthFraction));
        StartFraction = startFraction; EndFraction = endFraction;
        LeftFraction = leftFraction; TopFraction = topFraction; WidthFraction = widthFraction; HeightFraction = heightFraction;
    }
}
