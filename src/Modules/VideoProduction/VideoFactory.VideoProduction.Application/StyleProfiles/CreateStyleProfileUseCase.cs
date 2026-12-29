using System.Collections.Immutable;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт создание и публикацию ревизии профиля стиля.</summary>
/// <param name="SessionId">Непустой идентификатор intake-сессии.</param>
/// <param name="TelegramUserId">Положительный идентификатор владельца Telegram.</param>
public sealed record CreateStyleProfileCommand(Guid SessionId, long TelegramUserId);

/// <summary>Содержит подготовленные входы локального и облачного анализа эталона.</summary>
/// <param name="LocalAnalysisRequest">Запрос локального анализа; <see langword="null" /> недопустим.</param>
/// <param name="ReferenceArtifactId">Идентификатор зарегистрированного эталона.</param>
/// <param name="CostLimitUsd">Лимит стоимости облачного анализа в долларах США.</param>
/// <param name="ConfidenceThresholdFraction">Порог уверенности облачных категорий от <c>0</c> до <c>1</c>.</param>
public sealed record StyleProfileReference(
    ArtifactId ReferenceArtifactId,
    StyleReferenceAnalysisRequest LocalAnalysisRequest,
    decimal CostLimitUsd,
    decimal ConfidenceThresholdFraction)
{
    /// <summary>Базовый профиль для новой ревизии или <see langword="null"/> при создании нового шаблона.</summary>
    public StyleProfile? BaseProfile { get; init; }
}

/// <summary>Представляет типизированный итог безопасной загрузки опубликованных кадров.</summary>
public abstract record StyleProfileFrameSourceResult
{
    private StyleProfileFrameSourceResult() { }

    /// <summary>Кадры загружены и проверены.</summary>
    /// <param name="Frames">Ограниченный список кадров; <see langword="null" /> недопустим.</param>
    public sealed record Loaded(IReadOnlyList<StyleVisionFrame> Frames) : StyleProfileFrameSourceResult;

    /// <summary>Загрузка завершилась ожидаемой ошибкой.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасная диагностика; <see langword="null" /> недопустима.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : StyleProfileFrameSourceResult;
}

/// <summary>Представляет типизированный итог загрузки эталона и входов анализаторов.</summary>
public abstract record StyleProfileReferenceSourceResult
{
    private StyleProfileReferenceSourceResult()
    {
    }

    /// <summary>Эталон успешно загружен и подготовлен.</summary>
    /// <param name="Reference">Подготовленные входы; <see langword="null" /> недопустимы.</param>
    public sealed record Loaded(StyleProfileReference Reference) : StyleProfileReferenceSourceResult;

    /// <summary>Загрузка завершилась ожидаемой ошибкой.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасное диагностическое сообщение; <see langword="null" /> недопустимо.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : StyleProfileReferenceSourceResult;

    /// <summary>Загрузка была отменена без создания результата.</summary>
    /// <param name="ErrorCode">Стабильный код отмены; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасное диагностическое сообщение; <see langword="null" /> недопустимо.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : StyleProfileReferenceSourceResult;
}

/// <summary>Загружает зарегистрированный эталон через provider/process boundary.</summary>
public interface IStyleProfileReferenceSource
{
    /// <summary>Загружает эталон и формирует ограниченные запросы анализаторов.</summary>
    /// <param name="sessionId">Непустой идентификатор intake-сессии.</param>
    /// <param name="telegramUserId">Положительный идентификатор владельца Telegram.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    /// <returns>Типизированный результат загрузки; <see langword="null" /> не возвращается.</returns>
    Task<StyleProfileReferenceSourceResult> LoadAsync(
        Guid sessionId,
        long telegramUserId,
        CancellationToken cancellationToken);

    /// <summary>Загружает только кадры, опубликованные локальным анализатором для этой сессии.</summary>
    /// <param name="sessionId">Непустой идентификатор intake-сессии.</param>
    /// <param name="frames">Описания опубликованных кадров; <see langword="null" /> недопустимы.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    Task<StyleProfileFrameSourceResult> LoadFramesAsync(
        Guid sessionId,
        IReadOnlyList<StyleReferenceFrame> frames,
        CancellationToken cancellationToken);
}

/// <summary>Представляет типизированный итог публикации артефакта профиля.</summary>
public abstract record StyleProfileArtifactPublicationResult
{
    private StyleProfileArtifactPublicationResult()
    {
    }

    /// <summary>Артефакт профиля атомарно опубликован.</summary>
    /// <param name="ArtifactId">Непустой идентификатор опубликованного артефакта.</param>
    public sealed record Published(ArtifactId ArtifactId) : StyleProfileArtifactPublicationResult;

    /// <summary>Публикация завершилась ожидаемой ошибкой.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасное диагностическое сообщение; <see langword="null" /> недопустимо.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : StyleProfileArtifactPublicationResult;

    /// <summary>Публикация была отменена без готового артефакта.</summary>
    /// <param name="ErrorCode">Стабильный код отмены; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасное диагностическое сообщение; <see langword="null" /> недопустимо.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : StyleProfileArtifactPublicationResult;
}

/// <summary>Публикует неизменяемый артефакт проверенного профиля стиля.</summary>
public interface IStyleProfileArtifactPublisher
{
    /// <summary>Публикует профиль до активации ревизии в хранилище.</summary>
    /// <param name="sessionId">Непустой идентификатор intake-сессии.</param>
    /// <param name="telegramUserId">Положительный идентификатор владельца Telegram.</param>
    /// <param name="profile">Проверенный профиль; <see langword="null" /> недопустим.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    /// <returns>Типизированный результат публикации; <see langword="null" /> не возвращается.</returns>
    Task<StyleProfileArtifactPublicationResult> PublishAsync(
        Guid sessionId,
        long telegramUserId,
        StyleProfile profile,
        ArtifactId referenceArtifactId,
        CancellationToken cancellationToken);
}

/// <summary>Представляет типизированный итог создания профиля стиля.</summary>
public abstract record CreateStyleProfileResult
{
    private CreateStyleProfileResult()
    {
    }

    /// <summary>Новая ревизия создана, опубликована и выбрана.</summary>
    /// <param name="Profile">Созданный именованный профиль; <see langword="null" /> недопустим.</param>
    /// <param name="Revision">Созданная ревизия; <see langword="null" /> недопустима.</param>
    /// <param name="Selection">Созданный активный выбор; <see langword="null" /> недопустим.</param>
    public sealed record Created(
        StoredStyleProfile Profile,
        StoredStyleProfileRevision Revision,
        ActiveStyleProfileSelection Selection) : CreateStyleProfileResult;

    /// <summary>Идемпотентно найдена ранее опубликованная ревизия.</summary>
    /// <param name="Profile">Существующий именованный профиль; <see langword="null" /> недопустим.</param>
    /// <param name="Revision">Существующая ревизия; <see langword="null" /> недопустима.</param>
    /// <param name="Selection">Актуальный активный выбор; <see langword="null" /> недопустим.</param>
    public sealed record Existing(
        StoredStyleProfile Profile,
        StoredStyleProfileRevision Revision,
        ActiveStyleProfileSelection Selection) : CreateStyleProfileResult;

    /// <summary>До облачного анализа требуется подтверждение стоимости.</summary>
    /// <param name="Estimate">Оценка стоимости; <see langword="null" /> недопустима.</param>
    /// <param name="AccumulatedActualCostUsd">Уже накопленная стоимость в долларах США.</param>
    /// <param name="CostLimitUsd">Лимит стоимости в долларах США.</param>
    /// <param name="ApprovalVersion">Версия сохранённого запроса подтверждения.</param>
    public sealed record CostApprovalRequired(
        StyleVisionCostEstimate Estimate,
        decimal AccumulatedActualCostUsd,
        decimal CostLimitUsd,
        int ApprovalVersion) : CreateStyleProfileResult;

    /// <summary>Создание завершилось ожидаемой ошибкой.</summary>
    /// <param name="ErrorCode">Стабильный код ошибки; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасное диагностическое сообщение; <see langword="null" /> недопустимо.</param>
    public sealed record Failed(string ErrorCode, string ErrorMessage) : CreateStyleProfileResult;

    /// <summary>Создание было отменено без активации новой ревизии.</summary>
    /// <param name="ErrorCode">Стабильный код отмены; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Безопасное диагностическое сообщение; <see langword="null" /> недопустимо.</param>
    public sealed record Cancelled(string ErrorCode, string ErrorMessage) : CreateStyleProfileResult;

    /// <summary>Создание остановлено, потому что результат внешней операции нельзя безопасно определить или повторить.</summary>
    /// <param name="ErrorCode">Стабильный код операционного состояния; <see langword="null" /> недопустим.</param>
    /// <param name="ErrorMessage">Понятное описание необходимости ручного решения; <see langword="null" /> недопустимо.</param>
    public sealed record UnknownResult(string ErrorCode, string ErrorMessage) : CreateStyleProfileResult;
}

/// <summary>Оркестрирует анализ, публикацию артефакта и активацию ревизии профиля.</summary>
public sealed class CreateStyleProfileUseCase
{
    private readonly IStyleProfileReferenceSource referenceSource;
    private readonly IStyleReferenceAnalyzer referenceAnalyzer;
    private readonly StyleVisionAnalyzer visionAnalyzer;
    private readonly IReferenceStyleStructureAnalyzer structureAnalyzer;
    private readonly IStyleProfileArtifactPublisher artifactPublisher;
    private readonly IStyleProfileStore store;

    /// <summary>Создаёт сценарий создания профиля стиля.</summary>
    /// <param name="referenceSource">Источник зарегистрированного эталона; <see langword="null" /> недопустим.</param>
    /// <param name="referenceAnalyzer">Локальный объективный анализатор; <see langword="null" /> недопустим.</param>
    /// <param name="visionAnalyzer">Управляемый облачный анализатор; <see langword="null" /> недопустим.</param>
    /// <param name="structureAnalyzer">Структурный анализатор Mimic; <see langword="null" /> недопустим.</param>
    /// <param name="artifactPublisher">Publisher артефакта профиля; <see langword="null" /> недопустим.</param>
    /// <param name="store">Хранилище ревизий и активного выбора; <see langword="null" /> недопустимо.</param>
    public CreateStyleProfileUseCase(
        IStyleProfileReferenceSource referenceSource,
        IStyleReferenceAnalyzer referenceAnalyzer,
        StyleVisionAnalyzer visionAnalyzer,
        IReferenceStyleStructureAnalyzer structureAnalyzer,
        IStyleProfileArtifactPublisher artifactPublisher,
        IStyleProfileStore store)
    {
        this.referenceSource = referenceSource ?? throw new ArgumentNullException(nameof(referenceSource));
        this.referenceAnalyzer = referenceAnalyzer ?? throw new ArgumentNullException(nameof(referenceAnalyzer));
        this.visionAnalyzer = visionAnalyzer ?? throw new ArgumentNullException(nameof(visionAnalyzer));
        this.structureAnalyzer = structureAnalyzer ?? throw new ArgumentNullException(nameof(structureAnalyzer));
        this.artifactPublisher = artifactPublisher ?? throw new ArgumentNullException(nameof(artifactPublisher));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Создаёт и активирует ревизию только после успешной публикации её артефакта.</summary>
    /// <param name="command">Идентификаторы сессии и владельца; <see langword="null" /> недопустимы.</param>
    /// <param name="cancellationToken">Токен отмены вызывающей стороны.</param>
    /// <returns>Типизированный итог сценария; <see langword="null" /> не возвращается.</returns>
    public async Task<CreateStyleProfileResult> ExecuteAsync(
        CreateStyleProfileCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.SessionId == Guid.Empty) throw new ArgumentException("Session ID cannot be empty.", nameof(command));
        if (command.TelegramUserId <= 0) throw new ArgumentOutOfRangeException(nameof(command));

        try
        {
            StyleProfileReferenceSourceResult sourceResult = await referenceSource.LoadAsync(
                command.SessionId, command.TelegramUserId, cancellationToken);
            if (sourceResult is StyleProfileReferenceSourceResult.Failed sourceFailed)
                return new CreateStyleProfileResult.Failed(sourceFailed.ErrorCode, sourceFailed.ErrorMessage);
            if (sourceResult is StyleProfileReferenceSourceResult.Cancelled sourceCancelled)
                return new CreateStyleProfileResult.Cancelled(sourceCancelled.ErrorCode, sourceCancelled.ErrorMessage);
            StyleProfileReference reference = ((StyleProfileReferenceSourceResult.Loaded)sourceResult).Reference;

            ReferenceStyleStructureResult structureResult = await structureAnalyzer.AnalyzeAsync(
                new ReferenceStyleStructureRequest(
                    reference.LocalAnalysisRequest.FilePath,
                    command.SessionId,
                    reference.ReferenceArtifactId,
                    reference.LocalAnalysisRequest.ReferenceSha256),
                cancellationToken);
            if (structureResult is ReferenceStyleStructureResult.Failed structureFailed)
                return new CreateStyleProfileResult.Failed(structureFailed.ErrorCode, structureFailed.ErrorMessage);
            if (structureResult is ReferenceStyleStructureResult.Cancelled structureCancelled)
                return new CreateStyleProfileResult.Cancelled(structureCancelled.ErrorCode, structureCancelled.ErrorMessage);
            if (structureResult is ReferenceStyleStructureResult.UnknownResult structureUnknown)
                return new CreateStyleProfileResult.UnknownResult(structureUnknown.ErrorCode, structureUnknown.ErrorMessage);
            ReferenceStyleStructureResult.Succeeded structureSuccess =
                (ReferenceStyleStructureResult.Succeeded)structureResult;
            if (!string.Equals(
                    structureSuccess.Provenance.ReferenceSha256,
                    reference.LocalAnalysisRequest.ReferenceSha256,
                    StringComparison.Ordinal))
            {
                return new CreateStyleProfileResult.Failed(
                    "analysis.mimic_reference_hash_mismatch",
                    "Mimic analyzed bytes that do not match the verified reference.");
            }

            StyleReferenceAnalysisResult localResult = await referenceAnalyzer.AnalyzeAsync(
                reference.LocalAnalysisRequest, cancellationToken);
            if (localResult is StyleReferenceAnalysisResult.Failed localFailed)
                return new CreateStyleProfileResult.Failed(localFailed.ErrorCode, localFailed.ErrorMessage);
            if (localResult is StyleReferenceAnalysisResult.Cancelled localCancelled)
                return new CreateStyleProfileResult.Cancelled(localCancelled.ErrorCode, localCancelled.ErrorMessage);
            StyleReferenceAnalysis local = ((StyleReferenceAnalysisResult.Succeeded)localResult).Analysis;

            StyleProfileFrameSourceResult frameResult = await referenceSource.LoadFramesAsync(
                command.SessionId, local.Frames, cancellationToken);
            if (frameResult is StyleProfileFrameSourceResult.Failed frameFailed)
                return new CreateStyleProfileResult.Failed(frameFailed.ErrorCode, frameFailed.ErrorMessage);
            IReadOnlyList<StyleVisionFrame> frames =
                ((StyleProfileFrameSourceResult.Loaded)frameResult).Frames;
            StyleVisionRequest visionRequest = new(
                reference.LocalAnalysisRequest.ReferenceSha256,
                frames.ToImmutableArray(),
                LocalCv(local), checked(structureSuccess.Analysis.Metadata.DurationMilliseconds * 1_000));

            StyleVisionAnalyzerResult visionResult = await visionAnalyzer.ExecuteAsync(
                new StyleVisionAnalyzerRequest(
                    command.SessionId,
                    command.TelegramUserId,
                    reference.CostLimitUsd,
                    reference.ConfidenceThresholdFraction,
                    visionRequest),
                cancellationToken);
            if (visionResult is StyleVisionAnalyzerResult.CostApprovalRequired approval)
            {
                return new CreateStyleProfileResult.CostApprovalRequired(
                    approval.Estimate,
                    approval.AccumulatedActualCostUsd,
                    approval.CostLimitUsd,
                    approval.ApprovalVersion);
            }
            if (visionResult is StyleVisionAnalyzerResult.Failed visionFailed)
                return new CreateStyleProfileResult.Failed(visionFailed.ErrorCode, visionFailed.Diagnostic);

            StyleVisionAnalyzerResult.Succeeded vision =
                (StyleVisionAnalyzerResult.Succeeded)visionResult;
            StyleProfile profile = Merge(local, vision, structureSuccess, reference.BaseProfile);
            StyleProfileArtifactPublicationResult artifactResult = await artifactPublisher.PublishAsync(
                command.SessionId, command.TelegramUserId, profile,
                reference.ReferenceArtifactId, cancellationToken);
            if (artifactResult is StyleProfileArtifactPublicationResult.Failed artifactFailed)
                return new CreateStyleProfileResult.Failed(artifactFailed.ErrorCode, artifactFailed.ErrorMessage);
            if (artifactResult is StyleProfileArtifactPublicationResult.Cancelled artifactCancelled)
                return new CreateStyleProfileResult.Cancelled(artifactCancelled.ErrorCode, artifactCancelled.ErrorMessage);

            ArtifactId artifactId = ((StyleProfileArtifactPublicationResult.Published)artifactResult).ArtifactId;
            PublishStyleProfileRevisionResult publishResult = await store.PublishAsync(
                command.SessionId, command.TelegramUserId, profile, artifactId, cancellationToken);
            return publishResult switch
            {
                PublishStyleProfileRevisionResult.Created created =>
                    new CreateStyleProfileResult.Created(created.Profile, created.Revision, created.Selection),
                PublishStyleProfileRevisionResult.Existing existing =>
                    new CreateStyleProfileResult.Existing(existing.Profile, existing.Revision, existing.Selection),
                PublishStyleProfileRevisionResult.DuplicateName =>
                    new CreateStyleProfileResult.Failed("style_profile.duplicate_name", "A style profile with this name already exists."),
                PublishStyleProfileRevisionResult.Conflict =>
                    new CreateStyleProfileResult.Failed("style_profile.intake_conflict", "The style profile intake state does not permit publication."),
                PublishStyleProfileRevisionResult.NotFound =>
                    new CreateStyleProfileResult.Failed("style_profile.intake_not_found", "The style profile intake session was not found."),
                PublishStyleProfileRevisionResult.Rejected rejected =>
                    new CreateStyleProfileResult.Failed(rejected.Code, rejected.Message),
                _ => new CreateStyleProfileResult.Failed(
                    "style_profile.store_failure",
                    "The style profile store returned an unsupported result.")
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new CreateStyleProfileResult.Cancelled(
                "style_profile.cancelled",
                "The style profile creation was cancelled by the caller.");
        }
    }

    private static StyleProfile Merge(
        StyleReferenceAnalysis local,
        StyleVisionAnalyzerResult.Succeeded vision,
        ReferenceStyleStructureResult.Succeeded structure,
        StyleProfile? baseProfile)
    {
        StyleProfileProvenance cloudProvenance = new(
            vision.Provider,
            vision.Model,
            local.Provenance[0].ReferenceSha256);
        StyleProfileProvenance[] provenance =
        [
            .. local.Provenance,
            cloudProvenance,
            new("mimic-reels-mcp", structure.Provenance.AnalyzerVersion, structure.Provenance.ReferenceSha256),
            new("mimic-reels-mcp-commit", structure.Provenance.CommitSha, structure.Provenance.ReferenceSha256),
            new("mimic-analyze-reference-schema", structure.Provenance.ToolSchemaSha256, structure.Provenance.ReferenceSha256)
        ];
        string identity = string.Join('|', provenance
            .OrderBy(item => item.AnalyzerId, StringComparer.Ordinal)
            .ThenBy(item => item.AnalyzerVersion, StringComparer.Ordinal)
            .Select(item => $"{item.AnalyzerId}:{item.AnalyzerVersion}:{item.ReferenceSha256}"));
        StyleVisionAnalysis cloud = vision.Analysis;
        StyleProfile structural = new StyleProfile(
            baseProfile?.Id ?? DeterministicProfileId("profile", identity),
            DeterministicRevisionId("revision", identity),
            local.Pacing,
            local.Speech,
            new VisualStyleProfile(
                local.Visual.Motion,
                local.Visual.Exposure,
                FillUnknown(local.Visual.Palette, cloud.Palette),
                FillUnknown(local.Visual.Hook, cloud.VisualHook)),
            new CaptionStyleProfile(new StyleCategory<CaptionLayout>(CaptionLayout.Unknown, 0m)),
            new TransitionStyleProfile(new StyleCategory<TransitionKind>(TransitionKind.Cut, 1m)),
            local.Audio,
            provenance,
            structure.Analysis);
        StyleProfile basis = baseProfile ?? structural;
        StyleProfile candidate = new(basis, basis.RevisionId, vision.Analysis.CaptionAppearance);
        return new StyleProfile(basis, DeterministicRevisionId("revision-v4", $"{basis.Id}|{candidate.Fingerprint}"), vision.Analysis.CaptionAppearance);
    }

    private static StyleReferenceCvAnalysis? LocalCv(StyleReferenceAnalysis local)
    {
        StyleProfileProvenance? cv = local.Provenance.FirstOrDefault(item =>
            item.AnalyzerId.Contains("cv", StringComparison.OrdinalIgnoreCase));
        return cv is null ? null : new StyleReferenceCvAnalysis(
            local.Visual.Exposure,
            local.Visual.Palette,
            local.Captions.Layout,
            local.Transitions.DominantKind,
            cv.AnalyzerVersion);
    }

    private static StyleProfileId DeterministicProfileId(string kind, string identity) =>
        new(DeterministicGuid(kind, identity));

    private static StyleProfileRevisionId DeterministicRevisionId(string kind, string identity) =>
        new(DeterministicGuid(kind, identity));

    private static Guid DeterministicGuid(string kind, string identity)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"style-profile-v3:{kind}:{identity}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static StyleCategory<TCategory> FillUnknown<TCategory>(
        StyleCategory<TCategory> local,
        StyleCategory<TCategory> cloud)
        where TCategory : struct, Enum =>
        string.Equals(local.Value.ToString(), "Unknown", StringComparison.Ordinal) ? cloud : local;
}
