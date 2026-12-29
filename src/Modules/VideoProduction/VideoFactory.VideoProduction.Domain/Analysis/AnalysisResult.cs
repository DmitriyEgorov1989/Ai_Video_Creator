using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Timeline;

namespace VideoFactory.VideoProduction.Domain.Analysis;

/// <summary>
/// Связывает интервал оригинального артефакта с соответствующим интервалом master-артефакта.
/// </summary>
/// <param name="OriginalAssetId">Идентификатор оригинального артефакта.</param>
/// <param name="Original">Интервал на временной шкале оригинала.</param>
/// <param name="MasterAssetId">Идентификатор нормализованного master-артефакта.</param>
/// <param name="Master">Соответствующий интервал на временной шкале master-артефакта.</param>
public sealed record SourceMapping(
    ArtifactId OriginalAssetId,
    OriginalRange Original,
    ArtifactId MasterAssetId,
    MasterRange Master);

/// <summary>
/// Представляет разрешённый для монтажа сегмент исходного материала.
/// </summary>
/// <param name="Id">Идентификатор сегмента.</param>
/// <param name="Mapping">Соответствие сегмента временным шкалам оригинала и master-артефакта; не может быть <see langword="null"/>.</param>
public sealed record AllowedSegment(SegmentId Id, SourceMapping Mapping)
{
    /// <summary>Идентификаторы связанных речевых сегментов; может быть пустым.</summary>
    public ImmutableArray<SegmentId> SpeechSegmentIds { get; init; } = [];

    /// <summary>Индексы связанных сцен; может быть пустым.</summary>
    public ImmutableArray<int> SceneIndexes { get; init; } = [];

    /// <summary>Признаки качества сегмента.</summary>
    public SegmentQualitySnapshot Features { get; init; } = SegmentQualitySnapshot.Fallback;

    /// <summary>Уверенность допуска от 0 до 1.</summary>
    public decimal Confidence { get; init; }

    /// <summary>Детерминированные причины допуска или отклонения.</summary>
    public ImmutableArray<string> Reasons { get; init; } = [];

    /// <summary>Разрешён ли сегмент для планирования.</summary>
    public bool IsApproved { get; init; }
}

/// <summary>Снимок объективных признаков, сохранённый в Analysis Result.</summary>
public sealed record SegmentQualitySnapshot(
    decimal Motion,
    decimal Sharpness,
    decimal Exposure,
    decimal AudioEnergy,
    bool TechnicalValidity,
    ImmutableArray<string> TechnicalIssues)
{
    /// <summary>Признаки при отсутствии доступного extractor.</summary>
    public static SegmentQualitySnapshot Fallback { get; } = new(
        0m, 0.5m, 0.5m, 0m, true, ["features-unavailable-fallback"]);
}

/// <summary>
/// Описывает временное положение распознанного слова в master-артефакте.
/// </summary>
/// <param name="Text">Распознанный текст слова; не может быть <see langword="null"/>.</param>
/// <param name="Interval">Интервал произнесения слова на временной шкале master-артефакта.</param>
public sealed record WordTiming(string Text, MasterRange Interval);

/// <summary>
/// Описывает распознанный речевой сегмент и временные метки составляющих его слов.
/// </summary>
/// <param name="Text">Полный распознанный текст сегмента; не может быть <see langword="null"/>.</param>
/// <param name="Interval">Интервал сегмента на временной шкале master-артефакта.</param>
/// <param name="Words">Слова сегмента с индивидуальными временными метками; элементы не могут быть <see langword="null"/>.</param>
public sealed record SpeechSegment(
    string Text,
    MasterRange Interval,
    ImmutableArray<WordTiming> Words)
{
    /// <summary>Идентификатор разрешённого сегмента; может быть <see langword="null"/>.</summary>
    public SegmentId? SegmentId { get; init; }
}

/// <summary>
/// Описывает обнаруженную сцену в master-артефакте.
/// </summary>
/// <param name="Interval">Интервал сцены на временной шкале master-артефакта.</param>
public sealed record Scene(MasterRange Interval);

/// <summary>Объяснимые признаки качества одного разрешённого сегмента.</summary>
/// <param name="SegmentId">Идентификатор разрешённого сегмента.</param>
/// <param name="SemanticRelevance">Семантическая релевантность в диапазоне от 0 до 1.</param>
/// <param name="Sharpness">Резкость изображения в диапазоне от 0 до 1.</param>
/// <param name="Composition">Качество композиции в диапазоне от 0 до 1.</param>
/// <param name="Motion">Информативность движения в диапазоне от 0 до 1.</param>
/// <param name="AudioEnergy">Энергия звука в диапазоне от 0 до 1.</param>
/// <param name="Confidence">Уверенность вычисления признаков в диапазоне от 0 до 1.</param>
/// <param name="DuplicateGroup">Стабильный идентификатор группы дублей или <see langword="null" />.</param>
public sealed record SegmentAnalysisFeatures(
    SegmentId SegmentId,
    decimal SemanticRelevance,
    decimal Sharpness,
    decimal Composition,
    decimal Motion,
    decimal AudioEnergy,
    decimal Confidence,
    string? DuplicateGroup = null);

/// <summary>Нормализованное наблюдение объекта для безопасного reframing.</summary>
/// <param name="SegmentId">Идентификатор разрешённого сегмента.</param>
/// <param name="MasterTimeMicroseconds">Позиция наблюдения на шкале master в микросекундах.</param>
/// <param name="X">Левая граница объекта от 0 до 1.</param>
/// <param name="Y">Верхняя граница объекта от 0 до 1.</param>
/// <param name="Width">Ширина объекта от 0 до 1.</param>
/// <param name="Height">Высота объекта от 0 до 1.</param>
/// <param name="Confidence">Уверенность наблюдения от 0 до 1.</param>
public sealed record FocalObservation(
    SegmentId SegmentId,
    long MasterTimeMicroseconds,
    decimal X,
    decimal Y,
    decimal Width,
    decimal Height,
    decimal Confidence);

/// <summary>Дополнительные признаки versioned результата анализа.</summary>
/// <param name="Segments">Признаки известных сегментов.</param>
public sealed record AnalysisFeatureSet(ImmutableArray<SegmentAnalysisFeatures> Segments)
{
    /// <summary>Версия схемы дополнительных признаков.</summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>Опциональные наблюдения объектов; пусто, если tracking недоступен.</summary>
    public ImmutableArray<FocalObservation> FocalObservations { get; init; } = [];

    /// <summary>Пустой набор признаков для совместимости с Analysis V1.</summary>
    public static AnalysisFeatureSet Empty => new([]);
}

/// <summary>
/// Содержит версионированный результат анализа исходного видео.
/// </summary>
/// <param name="SchemaVersion">Версия схемы результата анализа.</param>
/// <param name="RevisionId">Идентификатор ревизии анализа.</param>
/// <param name="OriginalAssetId">Идентификатор оригинального артефакта.</param>
/// <param name="MasterAssetId">Идентификатор нормализованного master-артефакта.</param>
/// <param name="Speech">Распознанные речевые сегменты; элементы не могут быть <see langword="null"/>.</param>
/// <param name="Pauses">Обнаруженные интервалы без речи.</param>
/// <param name="Scenes">Обнаруженные сцены; элементы не могут быть <see langword="null"/>.</param>
/// <param name="AllowedSegments">Сегменты, разрешённые для использования в монтажных планах; элементы не могут быть <see langword="null"/>.</param>
public sealed record AnalysisResult(
    int SchemaVersion,
    RevisionId RevisionId,
    ArtifactId OriginalAssetId,
    ArtifactId MasterAssetId,
    ImmutableArray<SpeechSegment> Speech,
    ImmutableArray<MasterRange> Pauses,
    ImmutableArray<Scene> Scenes,
    ImmutableArray<AllowedSegment> AllowedSegments)
{
    /// <summary>Неподвижные интервалы master в Analysis V4; null означает отсутствие измерения, пустой массив — отсутствие обнаруженной статичности.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableArray<MasterRange>? StaticIntervals { get; init; }

    /// <summary>Дополнительные признаки Analysis V2; для V1 содержит пустой набор.</summary>
    public AnalysisFeatureSet Features { get; init; } = AnalysisFeatureSet.Empty;
}

/// <summary>Содержит результат анализа одного Original/Master источника в Analysis V3.</summary>
/// <param name="OriginalAssetId">Идентификатор Original-артефакта.</param>
/// <param name="MasterAssetId">Идентификатор соответствующего Master-артефакта.</param>
/// <param name="Speech">Речь на локальной шкале Master; коллекция и элементы не могут быть <see langword="null"/>.</param>
/// <param name="Pauses">Паузы на локальной шкале Master.</param>
/// <param name="Scenes">Сцены на локальной шкале Master; элементы не могут быть <see langword="null"/>.</param>
/// <param name="Features">Признаки сегментов этого источника; не может быть <see langword="null"/>.</param>
public sealed record AnalysisSource(
    ArtifactId OriginalAssetId,
    ArtifactId MasterAssetId,
    ImmutableArray<SpeechSegment> Speech,
    ImmutableArray<MasterRange> Pauses,
    ImmutableArray<Scene> Scenes,
    AnalysisFeatureSet Features)
{
    /// <summary>Измерения исходного Analysis V4 для проверки ожидаемой неподвижности; null означает отсутствие измерений. Поле не входит в сохраняемый legacy-контракт V3.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ImmutableArray<MasterRange>? StaticIntervals { get; init; }
}

/// <summary>Содержит агрегированный source-scoped результат Analysis V3.</summary>
/// <param name="SchemaVersion">Версия схемы; для этого контракта равна <c>3</c>.</param>
/// <param name="RevisionId">Идентификатор агрегированной ревизии.</param>
/// <param name="Sources">Непустой упорядоченный набор результатов источников.</param>
/// <param name="AllowedSegments">Глобально уникальные разрешённые сегменты всех источников.</param>
public sealed record MultiSourceAnalysisResult(
    int SchemaVersion,
    RevisionId RevisionId,
    ImmutableArray<AnalysisSource> Sources,
    ImmutableArray<AllowedSegment> AllowedSegments);
