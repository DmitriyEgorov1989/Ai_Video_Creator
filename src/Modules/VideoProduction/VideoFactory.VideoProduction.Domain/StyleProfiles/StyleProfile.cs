using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace VideoFactory.VideoProduction.Domain.StyleProfiles;

/// <summary>
/// Описывает происхождение признаков профиля без исходного текста, кадров и путей файлов.
/// </summary>
public sealed record StyleProfileProvenance
{
    /// <summary>Получает стабильный идентификатор анализатора.</summary>
    public string AnalyzerId { get; }

    /// <summary>Получает версию анализатора, влияющую на fingerprint.</summary>
    public string AnalyzerVersion { get; }

    /// <summary>Получает SHA-256 исходного эталона в lowercase hex.</summary>
    public string ReferenceSha256 { get; }

    /// <summary>
    /// Создаёт проверенное описание происхождения признаков.
    /// </summary>
    /// <param name="analyzerId">Непустой стабильный идентификатор анализатора; <see langword="null" /> недопустим.</param>
    /// <param name="analyzerVersion">Непустая версия анализатора; <see langword="null" /> недопустим.</param>
    /// <param name="referenceSha256">SHA-256 исходного эталона в lowercase hex; <see langword="null" /> недопустим.</param>
    public StyleProfileProvenance(string analyzerId, string analyzerVersion, string referenceSha256)
    {
        if (!IsSafeToken(analyzerId)) throw new ArgumentException("Analyzer ID is invalid.", nameof(analyzerId));
        if (!IsSafeToken(analyzerVersion)) throw new ArgumentException("Analyzer version is invalid.", nameof(analyzerVersion));
        ArgumentNullException.ThrowIfNull(referenceSha256);
        if (referenceSha256.Length != 64 || referenceSha256.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("Reference SHA-256 must be 64 lowercase hexadecimal characters.", nameof(referenceSha256));

        AnalyzerId = analyzerId;
        AnalyzerVersion = analyzerVersion;
        ReferenceSha256 = referenceSha256;
    }

    private static bool IsSafeToken(string? value) =>
        value is { Length: > 0 and <= 128 }
        && IsAsciiLetterOrDigit(value[0])
        && value.All(character => IsAsciiLetterOrDigit(character) || character is '.' or '_' or '+' or '-');

    private static bool IsAsciiLetterOrDigit(char value) =>
        value is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
}

/// <summary>
    /// Представляет неизменяемую ревизию проверенного пользовательского профиля монтажа V1–V4.
/// </summary>
public sealed record StyleProfile
{
    /// <summary>Версия исходного JSON-контракта профиля без editing recipe.</summary>
    public const int LegacySchemaVersion = 1;

    /// <summary>Версия JSON-контракта с закрытой editing recipe.</summary>
    public const int RecipeSchemaVersion = 2;

    /// <summary>Версия профиля с owned reference analysis без оформления субтитров.</summary>
    public const int ReferenceSchemaVersion = 3;

    /// <summary>Текущая версия профиля с оформлением субтитров.</summary>
    public const int CurrentSchemaVersion = 4;

    /// <summary>Получает версию JSON-контракта.</summary>
    public int SchemaVersion { get; }

    /// <summary>Получает идентификатор профиля.</summary>
    public StyleProfileId Id { get; }

    /// <summary>Получает идентификатор неизменяемой ревизии.</summary>
    public StyleProfileRevisionId RevisionId { get; }

    /// <summary>Получает секцию ритма.</summary>
    public PacingStyleProfile Pacing { get; }

    /// <summary>Получает секцию речи.</summary>
    public SpeechStyleProfile Speech { get; }

    /// <summary>Получает визуальную секцию.</summary>
    public VisualStyleProfile Visual { get; }

    /// <summary>Получает секцию субтитров.</summary>
    public CaptionStyleProfile Captions { get; }

    /// <summary>Получает секцию переходов.</summary>
    public TransitionStyleProfile Transitions { get; }

    /// <summary>Получает секцию целевых аудиопараметров.</summary>
    public AudioStyleProfile Audio { get; }

    /// <summary>Получает непустой список источников измерений без пользовательского содержимого.</summary>
    public ImmutableArray<StyleProfileProvenance> Provenance { get; }

    /// <summary>Получает закрытую editing recipe для V2 или <see langword="null" /> для V1.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EditingRecipe? EditingRecipe { get; }

    /// <summary>Получает разрешённые измерения эталона для V3 или <see langword="null" /> для V1/V2.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReferenceStyleAnalysis? ReferenceAnalysis { get; }

    /// <summary>Оформление субтитров V4 или <see langword="null"/>, если не определено; отсутствует у V1–V3.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CaptionAppearance? CaptionAppearance { get; }

    /// <summary>Создаёт новую V4-ревизию профиля с сохранением измерений и идентичности библиотеки.</summary>
    /// <param name="source">Исходный профиль V3/V4; не <see langword="null"/>.</param>
    /// <param name="revisionId">Новый идентификатор неизменяемой ревизии.</param>
    /// <param name="captionAppearance">Проверенное оформление или <see langword="null"/> при недоступном измерении.</param>
    public StyleProfile(StyleProfile source, StyleProfileRevisionId revisionId, CaptionAppearance? captionAppearance)
        : this(CurrentSchemaVersion, (source ?? throw new ArgumentNullException(nameof(source))).Id, revisionId, source.Pacing, source.Speech, source.Visual,
            source.Captions, source.Transitions, source.Audio, source.Provenance, null, source.ReferenceAnalysis, null, captionAppearance)
    {
    }

    /// <summary>Получает детерминированный SHA-256 значений профиля и версий анализаторов в lowercase hex.</summary>
    public string Fingerprint { get; }

    /// <summary>
    /// Создаёт проверенную неизменяемую ревизию профиля V1.
    /// </summary>
    /// <param name="id">Идентификатор профиля.</param>
    /// <param name="revisionId">Идентификатор ревизии.</param>
    /// <param name="pacing">Секция ритма; <see langword="null" /> недопустим.</param>
    /// <param name="speech">Секция речи; <see langword="null" /> недопустим.</param>
    /// <param name="visual">Визуальная секция; <see langword="null" /> недопустим.</param>
    /// <param name="captions">Секция субтитров; <see langword="null" /> недопустим.</param>
    /// <param name="transitions">Секция переходов; <see langword="null" /> недопустим.</param>
    /// <param name="audio">Секция целевых аудиопараметров; <see langword="null" /> недопустим.</param>
    /// <param name="provenance">Непустая последовательность источников измерений; элементы не могут быть <see langword="null" />.</param>
    public StyleProfile(
        StyleProfileId id,
        StyleProfileRevisionId revisionId,
        PacingStyleProfile pacing,
        SpeechStyleProfile speech,
        VisualStyleProfile visual,
        CaptionStyleProfile captions,
        TransitionStyleProfile transitions,
        AudioStyleProfile audio,
        IEnumerable<StyleProfileProvenance> provenance)
        : this(
            LegacySchemaVersion,
            id,
            revisionId,
            pacing,
            speech,
            visual,
            captions,
            transitions,
            audio,
            provenance,
            editingRecipe: null,
            referenceAnalysis: null,
            fingerprint: null)
    {
    }

    /// <summary>Создаёт проверенную неизменяемую ревизию профиля V2.</summary>
    /// <param name="id">Идентификатор профиля.</param>
    /// <param name="revisionId">Идентификатор ревизии.</param>
    /// <param name="pacing">Секция ритма; <see langword="null" /> недопустим.</param>
    /// <param name="speech">Секция речи; <see langword="null" /> недопустим.</param>
    /// <param name="visual">Визуальная секция; <see langword="null" /> недопустим.</param>
    /// <param name="captions">Секция субтитров; <see langword="null" /> недопустим.</param>
    /// <param name="transitions">Секция переходов; <see langword="null" /> недопустим.</param>
    /// <param name="audio">Секция аудиопараметров; <see langword="null" /> недопустим.</param>
    /// <param name="provenance">Непустой список источников измерений без элементов <see langword="null" />.</param>
    /// <param name="editingRecipe">Закрытая editing recipe; <see langword="null" /> недопустим.</param>
    public StyleProfile(
        StyleProfileId id,
        StyleProfileRevisionId revisionId,
        PacingStyleProfile pacing,
        SpeechStyleProfile speech,
        VisualStyleProfile visual,
        CaptionStyleProfile captions,
        TransitionStyleProfile transitions,
        AudioStyleProfile audio,
        IEnumerable<StyleProfileProvenance> provenance,
        EditingRecipe editingRecipe)
        : this(
            RecipeSchemaVersion,
            id,
            revisionId,
            pacing,
            speech,
            visual,
            captions,
            transitions,
            audio,
            provenance,
            editingRecipe,
            referenceAnalysis: null,
            fingerprint: null)
    {
    }

    /// <summary>Создаёт проверенную неизменяемую ревизию профиля V3.</summary>
    /// <param name="id">Идентификатор профиля.</param>
    /// <param name="revisionId">Идентификатор ревизии.</param>
    /// <param name="pacing">Секция ритма; <see langword="null" /> недопустим.</param>
    /// <param name="speech">Секция речи; <see langword="null" /> недопустим.</param>
    /// <param name="visual">Визуальная секция; <see langword="null" /> недопустим.</param>
    /// <param name="captions">Секция субтитров; <see langword="null" /> недопустим.</param>
    /// <param name="transitions">Секция переходов; <see langword="null" /> недопустим.</param>
    /// <param name="audio">Секция аудиопараметров; <see langword="null" /> недопустим.</param>
    /// <param name="provenance">Непустой список источников измерений.</param>
    /// <param name="referenceAnalysis">Owned измерения Mimic; <see langword="null" /> недопустимы.</param>
    public StyleProfile(
        StyleProfileId id,
        StyleProfileRevisionId revisionId,
        PacingStyleProfile pacing,
        SpeechStyleProfile speech,
        VisualStyleProfile visual,
        CaptionStyleProfile captions,
        TransitionStyleProfile transitions,
        AudioStyleProfile audio,
        IEnumerable<StyleProfileProvenance> provenance,
        ReferenceStyleAnalysis referenceAnalysis)
        : this(
            ReferenceSchemaVersion, id, revisionId, pacing, speech, visual, captions, transitions, audio,
            provenance, editingRecipe: null, referenceAnalysis, fingerprint: null)
    {
    }

    /// <summary>Восстанавливает V1–V4 из JSON и проверяет fingerprint и versioned payload.</summary>
    /// <param name="schemaVersion">Версия контракта от <c>1</c> до <c>4</c>.</param>
    /// <param name="id">Идентификатор профиля.</param>
    /// <param name="revisionId">Идентификатор ревизии.</param>
    /// <param name="pacing">Секция ритма; <see langword="null" /> недопустим.</param>
    /// <param name="speech">Секция речи; <see langword="null" /> недопустим.</param>
    /// <param name="visual">Визуальная секция; <see langword="null" /> недопустим.</param>
    /// <param name="captions">Секция субтитров; <see langword="null" /> недопустим.</param>
    /// <param name="transitions">Секция переходов; <see langword="null" /> недопустим.</param>
    /// <param name="audio">Секция аудиопараметров; <see langword="null" /> недопустим.</param>
    /// <param name="provenance">Непустой список источников измерений без элементов <see langword="null" />.</param>
    /// <param name="fingerprint">Ожидаемый SHA-256 профиля; <see langword="null" /> недопустим.</param>
    /// <param name="editingRecipe">Recipe для V2 или <see langword="null" /> для V1/V3.</param>
    /// <param name="referenceAnalysis">Owned analysis для V3 или <see langword="null" /> для V1/V2.</param>
    /// <param name="captionAppearance">Оформление для V4 или <see langword="null"/> при недоступном измерении.</param>
    [JsonConstructor]
    public StyleProfile(
        int schemaVersion,
        StyleProfileId id,
        StyleProfileRevisionId revisionId,
        PacingStyleProfile pacing,
        SpeechStyleProfile speech,
        VisualStyleProfile visual,
        CaptionStyleProfile captions,
        TransitionStyleProfile transitions,
        AudioStyleProfile audio,
        ImmutableArray<StyleProfileProvenance> provenance,
        string fingerprint,
        EditingRecipe? editingRecipe = null,
        ReferenceStyleAnalysis? referenceAnalysis = null,
        CaptionAppearance? captionAppearance = null)
        : this(
            schemaVersion,
            id,
            revisionId,
            pacing,
            speech,
            visual,
            captions,
            transitions,
            audio,
            (IEnumerable<StyleProfileProvenance>)provenance,
            editingRecipe,
            referenceAnalysis,
            fingerprint, captionAppearance)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
    }

    private StyleProfile(
        int schemaVersion,
        StyleProfileId id,
        StyleProfileRevisionId revisionId,
        PacingStyleProfile pacing,
        SpeechStyleProfile speech,
        VisualStyleProfile visual,
        CaptionStyleProfile captions,
        TransitionStyleProfile transitions,
        AudioStyleProfile audio,
        IEnumerable<StyleProfileProvenance> provenance,
        EditingRecipe? editingRecipe,
        ReferenceStyleAnalysis? referenceAnalysis,
        string? fingerprint,
        CaptionAppearance? captionAppearance = null)
    {
        if (schemaVersion is not (LegacySchemaVersion or RecipeSchemaVersion or ReferenceSchemaVersion or CurrentSchemaVersion))
            throw new ArgumentOutOfRangeException(nameof(schemaVersion));
        if (schemaVersion == LegacySchemaVersion && editingRecipe is not null
            || schemaVersion == RecipeSchemaVersion && editingRecipe is null
            || schemaVersion >= ReferenceSchemaVersion && editingRecipe is not null)
            throw new ArgumentException("Style profile recipe does not match its schema version.", nameof(editingRecipe));
        if (schemaVersion >= ReferenceSchemaVersion && referenceAnalysis is null
            || schemaVersion < ReferenceSchemaVersion && referenceAnalysis is not null)
            throw new ArgumentException("Reference analysis does not match the style profile schema version.", nameof(referenceAnalysis));
        if (schemaVersion != CurrentSchemaVersion && captionAppearance is not null)
            throw new ArgumentException("Caption appearance requires Style Profile V4.", nameof(captionAppearance));
        if (id.IsEmpty) throw new ArgumentException("Style profile ID cannot be empty.", nameof(id));
        if (revisionId.IsEmpty) throw new ArgumentException("Style profile revision ID cannot be empty.", nameof(revisionId));
        ArgumentNullException.ThrowIfNull(pacing);
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(visual);
        ArgumentNullException.ThrowIfNull(captions);
        ArgumentNullException.ThrowIfNull(transitions);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(provenance);
        ImmutableArray<StyleProfileProvenance> provenanceItems = provenance.ToImmutableArray();
        if (provenanceItems.IsDefaultOrEmpty)
            throw new ArgumentException("At least one provenance entry is required.", nameof(provenance));
        if (provenanceItems.Any(item => item is null))
            throw new ArgumentException("Provenance entries cannot be null.", nameof(provenance));
        if (schemaVersion == ReferenceSchemaVersion
            && (captions.Layout.Value != CaptionLayout.Unknown || captions.Layout.ConfidenceFraction != 0m))
            throw new ArgumentException("Style Profile V3 cannot contain measured caption layout.", nameof(captions));
        if (schemaVersion >= ReferenceSchemaVersion && transitions.DominantKind.Value != TransitionKind.Cut)
            throw new ArgumentException("Style Profile V3 supports hard cuts only.", nameof(transitions));

        SchemaVersion = schemaVersion;
        Id = id;
        RevisionId = revisionId;
        Pacing = pacing;
        Speech = speech;
        Visual = visual;
        Captions = captions;
        Transitions = transitions;
        Audio = audio;
        Provenance = provenanceItems;
        EditingRecipe = editingRecipe;
        ReferenceAnalysis = referenceAnalysis;
        CaptionAppearance = captionAppearance;
        Fingerprint = StyleProfileFingerprint.Compute(this);
        if (fingerprint is not null && !string.Equals(Fingerprint, fingerprint, StringComparison.Ordinal))
            throw new ArgumentException("Style profile fingerprint does not match its content.", nameof(fingerprint));
    }
}
