using System.Collections.Immutable;
using System.Text.Json.Serialization;
using VideoFactory.VideoProduction.Domain.Analysis;
using VideoFactory.VideoProduction.Domain.Editing;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Domain.Media;
using VideoFactory.VideoProduction.Domain.StyleProfiles;
using VideoFactory.VideoProduction.Domain.Templates;
using VideoFactory.VideoProduction.Domain.Timeline;
using VideoFactory.VideoProduction.Domain.Validation;
using VideoFactory.VideoProduction.Application.Editing;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.Jobs.State;

namespace VideoFactory.VideoProduction.Application.Planning;

/// <summary>
/// Запрос построения одного монтажного плана.
/// </summary>
/// <param name="MultiSourceAnalysis">Analysis V3 или <see langword="null"/> для legacy V1/V2.</param>
/// <param name="StyleProfile">Зафиксированный при создании Job профиль или <see langword="null"/>, если профиль не был выбран.</param>
public sealed record PlanningRequest(
    JobId JobId,
    VariantId VariantId,
    AnalysisResult Analysis,
    string? Comment,
    ProductionSettings Settings,
    IReadOnlyDictionary<ArtifactId, MediaAsset> Assets,
    IReadOnlyDictionary<TemplateId, TemplateDefinition> Templates,
    long? TelegramUserId = null,
    decimal JobLimitUsd = 0m,
    MultiSourceAnalysisResult? MultiSourceAnalysis = null,
    StyleProfile? StyleProfile = null);

/// <summary>
/// Данные, передаваемые provider-адаптеру. Provider не получает пути и произвольные assets.
/// </summary>
public sealed record ProviderPlanningRequest(
    string? Comment,
    EditTempo Tempo,
    int? TargetDurationSeconds,
    bool CaptionsEnabled,
    ImmutableArray<ProviderSegment> AllowedSegments,
    string? ExtractedText = null,
    int RepairAttempt = 0,
    EditingEvaluation? EditingEvaluation = null);

/// <summary>Известный provider-у сегмент анализа.</summary>
public sealed record ProviderSegment(SegmentId Id, long DurationMicroseconds);

/// <summary>Нейтральный ответ provider до доменной проверки.</summary>
public sealed record ProviderPlanResponse(
    int SchemaVersion,
    int Seed,
    ImmutableArray<ProviderVideoClip> VideoClips,
    ImmutableArray<ProviderCaption> Captions,
    decimal ActualCostUsd);

/// <summary>Типизированный результат обращения к provider планирования.</summary>
public abstract record ProviderPlanResult
{
    private ProviderPlanResult() { }

    /// <summary>Успешный структурированный ответ provider.</summary>
    /// <param name="Response">Нейтральный payload provider; не может быть <see langword="null"/>.</param>
    public sealed record Succeeded(ProviderPlanResponse Response) : ProviderPlanResult;

    /// <summary>Ответ получен, но не соответствует ожидаемому контракту.</summary>
    /// <param name="ErrorCode">Стабильный нейтральный код ошибки.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение без секретов.</param>
    /// <param name="ActualCostUsd">Фактическая стоимость в USD или <see langword="null"/>, если она неизвестна.</param>
    public sealed record InvalidResponse(
        string ErrorCode,
        string ErrorMessage,
        decimal? ActualCostUsd) : ProviderPlanResult;

    /// <summary>Временный транспортный сбой, допускающий повтор stage.</summary>
    /// <param name="ErrorCode">Стабильный нейтральный код ошибки.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение без секретов.</param>
    /// <param name="StatusCode">HTTP-статус или <see langword="null"/> для сбоя без ответа HTTP.</param>
    public sealed record TransientFailure(
        string ErrorCode,
        string ErrorMessage,
        System.Net.HttpStatusCode? StatusCode = null) : ProviderPlanResult;

    /// <summary>Provider не завершил запрос за разрешённое время.</summary>
    /// <param name="ErrorCode">Стабильный нейтральный код ошибки.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение без секретов.</param>
    public sealed record TimedOut(string ErrorCode, string ErrorMessage) : ProviderPlanResult;

    /// <summary>Постоянный отказ provider, для которого повтор stage не поможет.</summary>
    /// <param name="ErrorCode">Стабильный нейтральный код ошибки.</param>
    /// <param name="ErrorMessage">Диагностическое сообщение без секретов.</param>
    /// <param name="StatusCode">HTTP-статус или <see langword="null"/>, если он отсутствует.</param>
    public sealed record PermanentFailure(
        string ErrorCode,
        string ErrorMessage,
        System.Net.HttpStatusCode? StatusCode = null) : ProviderPlanResult;
}

/// <summary>Видео-фрагмент ответа provider.</summary>
public sealed record ProviderVideoClip(
    SegmentId SegmentId,
    OutputRange Output,
    CropPreset Crop);

/// <summary>Субтитр ответа provider.</summary>
public sealed record ProviderCaption(string Text, OutputRange Output);

/// <summary>Оценка стоимости платного provider-вызова.</summary>
public sealed record PlanningCostEstimate(
    decimal EstimatedCostUsd,
    string Provider,
    string Model);

/// <summary>Результат проверки лимита стоимости.</summary>
public sealed record PlanningCostDecision(
    bool IsAllowed,
    bool RequiresApproval,
    string? Message);

/// <summary>Абстракция внешнего планировщика.</summary>
public interface IEditPlanProvider
{
    /// <summary>Оценивает стоимость без выполнения платного вызова.</summary>
    Task<PlanningCostEstimate> EstimateCostAsync(
        ProviderPlanningRequest request,
        CancellationToken cancellationToken);

    /// <summary>Возвращает типизированный результат обращения к provider.</summary>
    Task<ProviderPlanResult> CreatePlanAsync(
        ProviderPlanningRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Политика лимита стоимости одного задания.</summary>
public interface IPlanningCostPolicy
{
    /// <summary>Принимает решение до платного вызова с учётом уже понесённых расходов.</summary>
    PlanningCostDecision Decide(PlanningCostEstimate estimate, decimal accumulatedActualCostUsd);
}

/// <summary>Параметры политики стоимости планирования.</summary>
public sealed record PlanningCostPolicyOptions(decimal JobLimitUsd);

/// <summary>Политика подтверждения стоимости одного задания.</summary>
public sealed class PlanningCostPolicy : IPlanningCostPolicy
{
    private readonly decimal jobLimitUsd;

    /// <summary>Создаёт политику с лимитом в долларах США.</summary>
    public PlanningCostPolicy(PlanningCostPolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.JobLimitUsd < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Planning cost limit cannot be negative.");
        }

        jobLimitUsd = options.JobLimitUsd;
    }

    /// <inheritdoc />
    public PlanningCostDecision Decide(PlanningCostEstimate estimate, decimal accumulatedActualCostUsd)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        if (accumulatedActualCostUsd < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(accumulatedActualCostUsd));
        }

        decimal projectedCost = accumulatedActualCostUsd + estimate.EstimatedCostUsd;
        return projectedCost > jobLimitUsd
            ? new PlanningCostDecision(false, true,
                string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "Planning is estimated at {0:0.####} USD and exceeds the {1:0.####} USD job limit.",
                    estimate.EstimatedCostUsd,
                    jobLimitUsd))
            : new PlanningCostDecision(true, false, null);
    }
}

/// <summary>Состояние сохранённого подтверждения дополнительной стоимости.</summary>
public enum PlanningApprovalStatus
{
    Pending,
    Approved,
    Rejected
}

/// <summary>Сохранённый запрос подтверждения стоимости.</summary>
/// <param name="RepairAttempt">Конкретный номер repair, к которому относится cost snapshot.</param>
public sealed record PlanningApproval(
    Guid ApprovalId,
    JobId JobId,
    VariantId VariantId,
    long TelegramUserId,
    int Version,
    int RepairAttempt,
    decimal EstimatedCostUsd,
    decimal AccumulatedActualCostUsd,
    decimal LimitUsd,
    PlanningApprovalStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DecidedAt);

/// <summary>Решение пользователя по запросу подтверждения.</summary>
public enum PlanningApprovalDecision
{
    Approve,
    Reject
}

/// <summary>Результат атомарного применения решения по стоимости.</summary>
public abstract record PlanningApprovalResult
{
    /// <summary>Решение применено впервые.</summary>
    public sealed record Applied(PlanningApproval Approval) : PlanningApprovalResult;

    /// <summary>Решение уже было применено ранее.</summary>
    public sealed record AlreadyResolved(PlanningApproval Approval) : PlanningApprovalResult;

    /// <summary>Запрос не найден или устарел.</summary>
    public sealed record Stale : PlanningApprovalResult;

    /// <summary>Пользователь не является владельцем задания.</summary>
    public sealed record Forbidden : PlanningApprovalResult;
}

/// <summary>Persistence seam подтверждений стоимости.</summary>
public interface IPlanningApprovalStore
{
    /// <summary>Возвращает актуальное подтверждение или <see langword="null"/>.</summary>
    Task<PlanningApproval?> FindAsync(JobId jobId, VariantId variantId, CancellationToken cancellationToken);

    /// <summary>Сохраняет новое ожидание и возвращает его версию.</summary>
    Task<PlanningApproval> SavePendingAsync(
        JobId jobId,
        VariantId variantId,
        long telegramUserId,
        int repairAttempt,
        decimal estimatedCostUsd,
        decimal accumulatedActualCostUsd,
        decimal limitUsd,
        CancellationToken cancellationToken);

    /// <summary>Применяет решение только к актуальному ожиданию.</summary>
    Task<PlanningApprovalResult> ResolveAsync(
        JobId jobId,
        VariantId variantId,
        long telegramUserId,
        int version,
        PlanningApprovalDecision decision,
        CancellationToken cancellationToken);
}

/// <summary>Входные данные Telegram-действия по подтверждению стоимости.</summary>
public sealed record PlanningApprovalCommand(
    JobId JobId,
    VariantId VariantId,
    long TelegramUserId,
    int Version,
    PlanningApprovalDecision Decision);

/// <summary>Application use case применения решения пользователя.</summary>
public sealed class PlanningApprovalUseCase
{
    private readonly IPlanningApprovalStore approvalStore;
    private readonly IJobStateStore stateStore;
    private readonly Jobs.Queue.IJobSignal? signal;

    /// <summary>Создаёт use case подтверждения стоимости.</summary>
    public PlanningApprovalUseCase(
        IPlanningApprovalStore approvalStore,
        IJobStateStore stateStore,
        Jobs.Queue.IJobSignal? signal = null)
    {
        this.approvalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
        this.stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        this.signal = signal;
    }

    /// <summary>Применяет решение только к ожидающему подтверждения Job.</summary>
    public async Task<PlanningApprovalResult> ExecuteAsync(
        PlanningApprovalCommand command,
        CancellationToken cancellationToken)
    {
        JobCreationRecord? job = await stateStore.GetAsync(command.JobId, cancellationToken);
        if (job is null || job.VariantId != command.VariantId)
        {
            return new PlanningApprovalResult.Stale();
        }

        if (job.TelegramUserId is not long owner || owner != command.TelegramUserId)
        {
            return new PlanningApprovalResult.Forbidden();
        }

        if (job.Progress.Status != Domain.Jobs.JobStatus.AwaitingConfirmation
            || job.Progress.Stage != Domain.Jobs.ProductionStage.Planning
            || job.Progress.PendingConfirmation != Domain.Jobs.ConfirmationKind.CostApproval)
        {
            return new PlanningApprovalResult.Stale();
        }

        PlanningApprovalResult result = await approvalStore.ResolveAsync(
            command.JobId,
            command.VariantId,
            command.TelegramUserId,
            command.Version,
            command.Decision,
            cancellationToken);
        PlanningApproval? approval = result switch
        {
            PlanningApprovalResult.Applied applied => applied.Approval,
            PlanningApprovalResult.AlreadyResolved resolved => resolved.Approval,
            _ => null
        };
        if (approval is null)
        {
            return result;
        }

        JobProgress next = command.Decision == PlanningApprovalDecision.Approve
            ? job.Progress.ApproveCost()
            : job.Progress.Fail();
        JobStateTransitionResult transition = await stateStore.TryTransitionAsync(
            job.JobId,
            job.Progress.Status,
            job.Progress.Stage,
            next,
            cancellationToken);
        if (transition is JobStateTransitionResult.Applied && command.Decision == PlanningApprovalDecision.Approve)
        {
            if (signal is not null)
            {
                await signal.PublishAsync(command.JobId, cancellationToken);
            }
        }

        return transition is JobStateTransitionResult.Applied
            ? result
            : new PlanningApprovalResult.Stale();
    }
}

/// <summary>Результат одной платной попытки планирования.</summary>
/// <param name="CompletedAt">Время завершения intent или <see langword="null"/>, пока исход платного вызова неизвестен.</param>
public sealed record PlanningAttemptRecord(
    Guid AttemptId,
    JobId JobId,
    VariantId VariantId,
    int AttemptNumber,
    int RepairAttempt,
    decimal EstimatedCostUsd,
    decimal? ActualCostUsd,
    string Status,
    string? ErrorCode,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt = null);

/// <summary>Качество сведений о фактической стоимости в ledger планирования.</summary>
public enum PlanningCostLedgerState
{
    /// <summary>Стоимость всех попыток известна и корректна.</summary>
    Known,
    /// <summary>Хотя бы один платный вызов имеет неизвестный результат или стоимость.</summary>
    Unknown,
    /// <summary>Ledger содержит недопустимые или повреждённые данные.</summary>
    Invalid
}

/// <summary>Сводка сохранённых попыток планирования.</summary>
/// <param name="State">Качество сведений ledger.</param>
/// <param name="ActualCostUsd">Сумма в USD только для <see cref="PlanningCostLedgerState.Known"/>; иначе <see langword="null"/>.</param>
/// <param name="NextRepairAttempt">Номер следующей допустимой repair-попытки.</param>
public sealed record PlanningCostLedger(
    PlanningCostLedgerState State,
    decimal? ActualCostUsd,
    int NextRepairAttempt);

/// <summary>Хранилище аудита платных попыток планирования.</summary>
public interface IPlanningAttemptStore
{
    /// <summary>Возвращает состояние и суммарную фактическую стоимость ledger.</summary>
    /// <param name="jobId">Идентификатор задания.</param>
    /// <param name="variantId">Идентификатор Variant для вычисления следующего repair.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Типизированная сводка, различающая известную, неизвестную и некорректную стоимость.</returns>
    Task<PlanningCostLedger> GetLedgerAsync(
        JobId jobId,
        VariantId variantId,
        CancellationToken cancellationToken);

    /// <summary>Сохраняет запись одной платной попытки.</summary>
    Task SaveAsync(PlanningAttemptRecord attempt, CancellationToken cancellationToken);
}

/// <summary>Сохраняемые решения оформления поверх корректного semantic timeline.</summary>
/// <param name="Style">Запрошенный и разрешённый Reels style.</param>
/// <param name="Captions">Решение Caption Director или <see langword="null"/>.</param>
/// <param name="Visuals">Решение Visual Director или <see langword="null"/>.</param>
/// <param name="Reframe">Решение Smart Reframe или <see langword="null"/>.</param>
/// <param name="Audio">Решение Audio Director или <see langword="null"/>.</param>
/// <param name="StyleProfile">Неизменяемая проекция закреплённого профиля или <see langword="null"/>, если профиль не был выбран.</param>
/// <param name="StyleExecution">Детерминированная проекция Style Profile V3 или <see langword="null"/> для прежних путей.</param>
/// <param name="CaptionAppearance">Оформление из V4 или <see langword="null"/> при недоступном/недостоверном измерении.</param>
public sealed record ReelsPresentationPlan(
    ReelsStyleConfiguration Style,
    CaptionDirectorDecision? Captions,
    VisualDirectorDecision? Visuals,
    SmartReframeDecision? Reframe,
    AudioDirectorDecision? Audio,
    PinnedStyleProfileProjection? StyleProfile = null,
    StyleExecutionProjection? StyleExecution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CaptionAppearance? CaptionAppearance = null)
{
    /// <summary>Создаёт presentation из результатов единого skill engine.</summary>
    /// <param name="style">Разрешённые параметры style.</param>
    /// <param name="evaluation">Результаты editing skills.</param>
    /// <returns>Типизированные решения directors; отсутствующие решения представлены <see langword="null"/>.</returns>
    public static ReelsPresentationPlan FromEvaluation(
        ReelsStyleConfiguration style,
        EditingEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(evaluation);
        return new(
            style,
            evaluation.Decisions.OfType<CaptionDirectorDecision>().SingleOrDefault(),
            evaluation.Decisions.OfType<VisualDirectorDecision>().SingleOrDefault(),
            evaluation.Decisions.OfType<SmartReframeDecision>().SingleOrDefault(),
            evaluation.Decisions.OfType<AudioDirectorDecision>()
                .SingleOrDefault(decision => decision.Status == EditingDecisionStatus.Applied));
    }
}

/// <summary>Закрытый motion preset одного V6 shot.</summary>
public enum StyleMotionPreset
{
    /// <summary>Статичный crop.</summary>
    Static,
    /// <summary>Ограниченное панорамирование.</summary>
    SubtlePan,
    /// <summary>Ограниченное масштабирование.</summary>
    SubtleZoom,
    /// <summary>Ограниченное панорамирование с масштабированием.</summary>
    SubtleZoomPan
}

/// <summary>Закрытая функция интерполяции motion keyframe.</summary>
public enum StyleMotionEasing
{
    /// <summary>Линейная интерполяция.</summary>
    Linear,
    /// <summary>Плавное ускорение и замедление.</summary>
    EaseInOut
}

/// <summary>Один измеримый motion keyframe V6.</summary>
/// <param name="OutputFrame">Кадр выходной шкалы времени.</param>
/// <param name="Scale">Масштаб от <c>1</c> до <c>1.25</c>.</param>
/// <param name="PanX">Горизонтальное смещение от <c>-1</c> до <c>1</c>.</param>
/// <param name="PanY">Вертикальное смещение от <c>-1</c> до <c>1</c>.</param>
/// <param name="Easing">Закрытая функция интерполяции.</param>
public sealed record StyleMotionKeyframe(
    int OutputFrame,
    decimal Scale,
    decimal PanX,
    decimal PanY,
    StyleMotionEasing Easing);

/// <summary>Один квантованный shot проекции Style Profile V3.</summary>
/// <param name="Output">Непустой интервал выходной шкалы времени.</param>
/// <param name="MotionPreset">Закрытый motion preset.</param>
/// <param name="MotionKeyframes">Непустая измеримая crop-траектория.</param>
public sealed record StyleExecutionShot(
    OutputRange Output,
    StyleMotionPreset MotionPreset,
    ImmutableArray<StyleMotionKeyframe> MotionKeyframes);

/// <summary>Направление закрытого перехода V6.</summary>
public enum StyleTransitionDirection
{
    /// <summary>Направление неприменимо.</summary>
    None,
    /// <summary>Движение влево.</summary>
    Left,
    /// <summary>Движение вправо.</summary>
    Right,
    /// <summary>Движение вверх.</summary>
    Up,
    /// <summary>Движение вниз.</summary>
    Down
}

/// <summary>Переход на одной внутренней границе V6.</summary>
/// <param name="BoundaryFrame">Кадр внутренней границы.</param>
/// <param name="Kind">Закрытый вид перехода.</param>
/// <param name="DurationFrames">Длительность перехода в кадрах; для Cut равна нулю.</param>
/// <param name="Direction">Направление; отлично от None только для Wipe.</param>
public sealed record StyleExecutionTransition(
    int BoundaryFrame,
    TransitionKind Kind,
    int DurationFrames,
    StyleTransitionDirection Direction);

/// <summary>Детерминированный snapshot исполнения Style Profile V3 в Edit Plan V6.</summary>
/// <param name="ProjectionVersion">Версия алгоритма проекции.</param>
/// <param name="RecipeIdentity">SHA-256 закреплённого профиля, определяющий recipe identity.</param>
/// <param name="HardCutFrames">Строго возрастающие внутренние границы shots.</param>
/// <param name="Shots">Непустые shots, полностью покрывающие output timeline.</param>
/// <param name="Transitions">Ровно один переход на каждую внутреннюю границу.</param>
/// <param name="FallbackReasons">Явные причины безопасных fallback; пустой массив означает отсутствие fallback.</param>
public sealed record StyleExecutionProjection(
    int ProjectionVersion,
    string RecipeIdentity,
    ImmutableArray<int> HardCutFrames,
    ImmutableArray<StyleExecutionShot> Shots,
    ImmutableArray<StyleExecutionTransition> Transitions,
    ImmutableArray<EditingDecisionReason> FallbackReasons);

/// <summary>Неизменяемая проекция закреплённой ревизии Style Profile для Edit Plan V5.</summary>
/// <param name="Id">Идентификатор профиля.</param>
/// <param name="RevisionId">Идентификатор закреплённой ревизии профиля.</param>
/// <param name="Fingerprint">SHA-256 полного профиля в lowercase hex.</param>
/// <param name="Provenance">Полное непустое происхождение профиля; элементы <see langword="null"/> недопустимы.</param>
/// <param name="Palette">Безопасная палитра без значения <see cref="PaletteStyle.Unknown"/>.</param>
/// <param name="CaptionLayout">Безопасное расположение субтитров без значения <see cref="CaptionLayout.Unknown"/>.</param>
/// <param name="CaptionPreset">Закрытый preset субтитров.</param>
/// <param name="TransitionKind">Безопасный вид перехода без значения <see cref="TransitionKind.Unknown"/>.</param>
/// <param name="TransitionDurationFrames">Длительность перехода в кадрах, не меньше нуля.</param>
/// <param name="ZoomAmount">Интенсивность zoom от <c>0</c> до <c>0.25</c>.</param>
public sealed record PinnedStyleProfileProjection(
    StyleProfileId Id,
    StyleProfileRevisionId RevisionId,
    string Fingerprint,
    ImmutableArray<StyleProfileProvenance> Provenance,
    PaletteStyle Palette,
    CaptionLayout CaptionLayout,
    CaptionPreset CaptionPreset,
    TransitionKind TransitionKind,
    int TransitionDurationFrames,
    decimal ZoomAmount)
{
    /// <summary>Создаёт безопасную проекцию только из закреплённого профиля и текущих presentation defaults.</summary>
    /// <param name="profile">Закреплённая ревизия профиля; <see langword="null"/> недопустим.</param>
    /// <param name="captionsEnabled">Признак включённых субтитров в настройках задания.</param>
    /// <param name="style">Текущие безопасные presentation defaults; <see langword="null"/> недопустим.</param>
    /// <returns>Неизменяемый snapshot без непроверенных категорий.</returns>
    public static PinnedStyleProfileProjection Create(
        StyleProfile profile,
        bool captionsEnabled,
        ReelsStyleConfiguration style)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(style);

        bool trustedPalette = StyleProfileProjection.IsTrusted(profile.Visual.Palette, PaletteStyle.Unknown);
        bool trustedCaptions = StyleProfileProjection.IsTrusted(profile.Captions.Layout, CaptionLayout.Unknown);
        bool trustedTransition = StyleProfileProjection.IsTrusted(profile.Transitions.DominantKind, TransitionKind.Unknown);
        bool trustedMotion = StyleProfileProjection.IsTrusted(profile.Visual.Motion, MotionLevel.Unknown);
        CaptionLayout layout = captionsEnabled
            ? trustedCaptions ? profile.Captions.Layout.Value : CaptionLayout.LowerThird
            : CaptionLayout.None;
        TransitionKind transition = trustedTransition
            ? profile.Transitions.DominantKind.Value
            : TransitionKind.Cut;
        decimal zoom = trustedMotion
            ? profile.Visual.Motion.Value switch
            {
                MotionLevel.Low => 0.04m,
                MotionLevel.Medium => 0.1m,
                MotionLevel.High => 0.2m,
                _ => style.ZoomStrength
            }
            : style.ZoomStrength;

        return new(
            profile.Id,
            profile.RevisionId,
            profile.Fingerprint,
            profile.Provenance,
            trustedPalette ? profile.Visual.Palette.Value : PaletteStyle.Neutral,
            layout,
            layout == CaptionLayout.None ? CaptionPreset.None : CaptionPreset.Emphasis,
            transition,
            transition == TransitionKind.Cut ? 0 : style.FadeFrames,
            Math.Clamp(zoom, 0m, 0.25m));
    }
}

/// <summary>Сохранённое решение одного editing skill без исполняемого typed payload.</summary>
/// <param name="SkillId">Стабильный идентификатор skill.</param>
/// <param name="SkillVersion">Версия алгоритма skill.</param>
/// <param name="Status">Результат применения skill.</param>
/// <param name="Reasons">Причины решения; пустой массив означает отсутствие дополнительных причин.</param>
public sealed record EditingSkillAuditEntry(
    string SkillId,
    string SkillVersion,
    EditingDecisionStatus Status,
    ImmutableArray<EditingDecisionReason> Reasons);

/// <summary>Версионированный полный аудит настроенных editing skills.</summary>
/// <param name="SchemaVersion">Версия контракта аудита.</param>
/// <param name="Skills">Решения всех настроенных skills в порядке выполнения.</param>
public sealed record EditPlanAudit(
    int SchemaVersion,
    ImmutableArray<EditingSkillAuditEntry> Skills)
{
    /// <summary>Создаёт аудит из результата единого editing skill engine.</summary>
    /// <param name="evaluation">Результат выполнения skills; не может быть <see langword="null"/>.</param>
    /// <returns>Аудит версии 1 без typed payload решений.</returns>
    public static EditPlanAudit FromEvaluation(EditingEvaluation evaluation)
    {
        ArgumentNullException.ThrowIfNull(evaluation);
        return new EditPlanAudit(
            1,
            [.. evaluation.Decisions.Select(decision => new EditingSkillAuditEntry(
                decision.SkillId,
                decision.SkillVersion,
                decision.Status,
                decision.Reasons))]);
    }
}

/// <summary>Неизменяемая сохранённая ревизия монтажного плана.</summary>
public sealed record EditPlanRevision(
    RevisionId RevisionId,
    JobId JobId,
    VariantId VariantId,
    string PlanHash,
    EditPlan Plan,
    decimal ActualCostUsd,
    ReelsPresentationPlan? Presentation = null,
    EditPlanAudit? Audit = null);

/// <summary>Результат поиска или сохранения ревизии плана.</summary>
public interface IEditPlanRevisionStore
{
    /// <summary>Находит текущую утверждённую ревизию задания.</summary>
    /// <returns>Утверждённая ревизия или <see langword="null" />, если план ещё не утверждён.</returns>
    Task<EditPlanRevision?> FindApprovedAsync(
        JobId jobId,
        VariantId variantId,
        CancellationToken cancellationToken);

    /// <summary>Находит утверждённую ревизию непосредственного родительского Variant.</summary>
    /// <param name="jobId">Идентификатор Job.</param>
    /// <param name="variantId">Идентификатор дочернего Variant.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Ревизия родителя или <see langword="null"/>, если Variant не имеет родителя.</returns>
    Task<EditPlanRevision?> FindParentApprovedAsync(
        JobId jobId,
        VariantId variantId,
        CancellationToken cancellationToken) =>
        Task.FromResult<EditPlanRevision?>(null);

    /// <summary>Находит ревизию по её идентификатору.</summary>
    /// <param name="revisionId">Идентификатор ревизии.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Ревизия или <see langword="null"/>, если она не найдена.</returns>
    Task<EditPlanRevision?> GetAsync(
        RevisionId revisionId,
        CancellationToken cancellationToken);

    /// <summary>Находит ранее сохранённый план с тем же содержимым.</summary>
    Task<EditPlanRevision?> FindAsync(
        JobId jobId,
        VariantId variantId,
        string planHash,
        CancellationToken cancellationToken);

    /// <summary>Сохраняет новую ревизию, если hash ещё не занят.</summary>
    Task<EditPlanRevision> SaveAsync(
        EditPlan plan,
        string planHash,
        decimal actualCostUsd,
        CancellationToken cancellationToken);

    /// <summary>Сохраняет timeline и опциональные presentation decisions одной неизменяемой ревизией.</summary>
    Task<EditPlanRevision> SaveAsync(
        EditPlan plan,
        string planHash,
        decimal actualCostUsd,
        ReelsPresentationPlan? presentation,
        CancellationToken cancellationToken) =>
        SaveAsync(plan, planHash, actualCostUsd, cancellationToken);

    /// <summary>Сохраняет timeline, presentation и полный audit одной неизменяемой ревизией.</summary>
    /// <param name="plan">Проверенный монтажный план.</param>
    /// <param name="planHash">Hash полной идентичности ревизии.</param>
    /// <param name="actualCostUsd">Фактическая стоимость планирования в долларах США.</param>
    /// <param name="presentation">Presentation decisions либо <see langword="null"/> для legacy-плана.</param>
    /// <param name="audit">Полный аудит skills либо <see langword="null"/> для legacy-плана.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сохранённая или ранее существовавшая ревизия.</returns>
    Task<EditPlanRevision> SaveAsync(
        EditPlan plan,
        string planHash,
        decimal actualCostUsd,
        ReelsPresentationPlan? presentation,
        EditPlanAudit? audit,
        CancellationToken cancellationToken) =>
        SaveAsync(plan, planHash, actualCostUsd, presentation, cancellationToken);

    /// <summary>Атомарно завершает attempt, сохраняет ревизию и обновляет указатели Job и Variant.</summary>
    /// <param name="plan">Проверенный монтажный план.</param>
    /// <param name="planHash">Hash полной идентичности ревизии.</param>
    /// <param name="actualCostUsd">Накопленная фактическая стоимость планирования в USD.</param>
    /// <param name="presentation">Presentation decisions либо <see langword="null"/>.</param>
    /// <param name="audit">Полный аудит skills либо <see langword="null"/>.</param>
    /// <param name="completedAttempt">Существующий intent в завершённом состоянии.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Сохранённая утверждённая ревизия.</returns>
    Task<EditPlanRevision> CompletePlanningAsync(
        EditPlan plan,
        string planHash,
        decimal actualCostUsd,
        ReelsPresentationPlan? presentation,
        EditPlanAudit? audit,
        PlanningAttemptRecord completedAttempt,
        CancellationToken cancellationToken);
}

/// <summary>Результат построения монтажного плана.</summary>
public abstract record PlanningResult
{
    private PlanningResult() { }

    /// <summary>План создан впервые.</summary>
    public sealed record Created(EditPlanRevision Revision) : PlanningResult;

    /// <summary>Найден ранее сохранённый идентичный план.</summary>
    public sealed record Existing(EditPlanRevision Revision) : PlanningResult;

    /// <summary>Планирование ожидает подтверждения превышенного лимита.</summary>
    public sealed record WaitingForApproval(decimal EstimatedCostUsd, string Message, int? Version = null) : PlanningResult;

    /// <summary>Планирование завершилось ожидаемой ошибкой.</summary>
    public sealed record Rejected(string ErrorCode, string ErrorMessage) : PlanningResult;
}

/// <summary>Исключение преобразования ответа provider в доменную модель.</summary>
public sealed class PlanConstructionException : Exception
{
    /// <summary>Создаёт исключение с машинным кодом ошибки.</summary>
    public PlanConstructionException(string errorCode, string message)
        : base(message) => ErrorCode = errorCode;

    /// <summary>Машинный код ошибки.</summary>
    public string ErrorCode { get; }
}
