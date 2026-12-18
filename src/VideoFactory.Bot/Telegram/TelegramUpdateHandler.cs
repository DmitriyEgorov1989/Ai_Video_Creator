using System.Text.Json;
using Microsoft.Extensions.Logging;
using VideoFactory.Bot.Configuration;
using VideoFactory.VideoProduction.Application.Storage;
using VideoFactory.VideoProduction.Application.Media;
using VideoFactory.VideoProduction.Domain.Identifiers;
using VideoFactory.VideoProduction.Domain.Jobs;
using VideoFactory.VideoProduction.Application.Planning;
using VideoFactory.VideoProduction.Application.Jobs.Cancellation;
using VideoFactory.VideoProduction.Application.Jobs.Queue;
using VideoFactory.VideoProduction.Application.Delivery;
using VideoFactory.VideoProduction.Application.TelegramIntake;
using VideoFactory.VideoProduction.Application.Variants;
using VideoFactory.VideoProduction.Application.Jobs.State;
using VideoFactory.VideoProduction.Application.Jobs.CreateJob;
using VideoFactory.VideoProduction.Application.StyleProfiles;
using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.Bot.Telegram;

/// <summary>
/// Обрабатывает нормализованные Telegram updates и создаёт только Fast Job.
/// </summary>
public sealed class TelegramUpdateHandler : ITelegramCallbackHandler
{
    private readonly TelegramOptions telegramOptions;
    private readonly LimitsOptions limitsOptions;
    private readonly ITelegramFileDownloader downloader;
    private readonly IArtifactStore artifactStore;
    private readonly ITelegramIntakeStore intakeStore;
    private readonly ITelegramResponder responder;
    private readonly ILogger<TelegramUpdateHandler>? logger;
    private readonly PlanningApprovalUseCase? approvalUseCase;
    private readonly CancelJobUseCase? cancelJobUseCase;
    private readonly RepeatDeliveryUseCase? repeatDeliveryUseCase;
    private readonly IJobSignal? jobSignal;
    private readonly string workspaceRoot;
    private readonly RequestVariantChangeUseCase? variantChangeUseCase;
    private readonly IJobStateStore? jobStateStore;
    private readonly IStyleProfileStore? styleProfileStore;
    private readonly StyleVisionApprovalUseCase? styleVisionApprovalUseCase;

    /// <summary>Создаёт обработчик intake.</summary>
    public TelegramUpdateHandler(
        TelegramOptions telegramOptions,
        LimitsOptions limitsOptions,
        ITelegramFileDownloader downloader,
        IArtifactStore artifactStore,
        ITelegramIntakeStore intakeStore,
        ITelegramResponder responder,
        ILogger<TelegramUpdateHandler>? logger = null,
        PlanningApprovalUseCase? approvalUseCase = null,
        CancelJobUseCase? cancelJobUseCase = null,
        RepeatDeliveryUseCase? repeatDeliveryUseCase = null,
        IJobSignal? jobSignal = null,
        string? workspaceRoot = null,
        RequestVariantChangeUseCase? variantChangeUseCase = null,
        IJobStateStore? jobStateStore = null,
        IStyleProfileStore? styleProfileStore = null,
        StyleVisionApprovalUseCase? styleVisionApprovalUseCase = null)
    {
        ArgumentNullException.ThrowIfNull(telegramOptions);
        ArgumentNullException.ThrowIfNull(limitsOptions);
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentNullException.ThrowIfNull(artifactStore);
        ArgumentNullException.ThrowIfNull(intakeStore);
        ArgumentNullException.ThrowIfNull(responder);
        this.telegramOptions = telegramOptions;
        this.limitsOptions = limitsOptions;
        this.downloader = downloader;
        this.artifactStore = artifactStore;
        this.intakeStore = intakeStore;
        this.responder = responder;
        this.logger = logger;
        this.approvalUseCase = approvalUseCase;
        this.cancelJobUseCase = cancelJobUseCase;
        this.repeatDeliveryUseCase = repeatDeliveryUseCase;
        this.jobSignal = jobSignal;
        this.workspaceRoot = Path.GetFullPath(workspaceRoot ?? Environment.CurrentDirectory);
        this.variantChangeUseCase = variantChangeUseCase;
        this.jobStateStore = jobStateStore;
        this.styleProfileStore = styleProfileStore;
        this.styleVisionApprovalUseCase = styleVisionApprovalUseCase;
    }

    /// <inheritdoc />
    public async Task<TelegramCallbackResult> HandleAsync(
        TelegramCallbackQuery query,
        CancellationToken cancellationToken)
    {
        if (query.UserId != telegramOptions.AllowedUserId)
        {
            return TelegramCallbackResult.Forbidden;
        }

        if (query.Data.StartsWith("style-profile-cost:", StringComparison.Ordinal))
        {
            return await HandleStyleProfileCostCallbackAsync(query, cancellationToken);
        }

        if (query.Data.StartsWith("style-profile:", StringComparison.Ordinal))
        {
            return await HandleStyleProfileCallbackAsync(query, cancellationToken);
        }

        if (approvalUseCase is null)
        {
            return TelegramCallbackResult.Stale;
        }

        string[] parts = query.Data.Split(':', StringSplitOptions.None);
        if (parts.Length != 4 || parts[0] != "planning-cost"
            || !Guid.TryParse(parts[1], out Guid jobGuid)
            || !Guid.TryParse(parts[2], out Guid variantGuid)
            || parts[3].Length == 0)
        {
            return TelegramCallbackResult.Stale;
        }

        bool approved = parts[3].EndsWith("-approve", StringComparison.Ordinal);
        bool rejected = parts[3].EndsWith("-reject", StringComparison.Ordinal);
        if (!approved && !rejected)
        {
            return TelegramCallbackResult.Stale;
        }

        PlanningApprovalDecision decision = approved
            ? PlanningApprovalDecision.Approve
            : PlanningApprovalDecision.Reject;
        string versionText = parts[3][..^(approved ? 8 : 7)];
        if (!int.TryParse(versionText, out int version))
        {
            return TelegramCallbackResult.Stale;
        }

        PlanningApprovalResult result = await approvalUseCase.ExecuteAsync(
            new PlanningApprovalCommand(
                new JobId(jobGuid),
                new VariantId(variantGuid),
                query.UserId,
                version,
                decision),
            cancellationToken);
        string message = result switch
        {
            PlanningApprovalResult.Applied when decision == PlanningApprovalDecision.Approve => "Стоимость подтверждена. Продолжаю планирование.",
            PlanningApprovalResult.Applied => "Дополнительная стоимость отклонена. Задание остановлено.",
            PlanningApprovalResult.AlreadyResolved => "Это решение уже было обработано.",
            PlanningApprovalResult.Forbidden => "Это действие недоступно для данного пользователя.",
            _ => "Запрос подтверждения устарел или уже закрыт."
        };
        await responder.SendTextAsync(query.ChatId, message, cancellationToken);
        return result switch
        {
            PlanningApprovalResult.Applied or PlanningApprovalResult.AlreadyResolved => TelegramCallbackResult.Applied,
            PlanningApprovalResult.Forbidden => TelegramCallbackResult.Forbidden,
            _ => TelegramCallbackResult.Stale
        };
    }

    private async Task<TelegramCallbackResult> HandleStyleProfileCostCallbackAsync(
        TelegramCallbackQuery query,
        CancellationToken cancellationToken)
    {
        if (styleVisionApprovalUseCase is null)
            return TelegramCallbackResult.Stale;

        string[] parts = query.Data.Split(':', StringSplitOptions.None);
        if (parts.Length != 4
            || !Guid.TryParseExact(parts[1], "N", out Guid sessionId)
            || !int.TryParse(parts[2], out int version)
            || parts[3] is not ("approve" or "reject"))
        {
            return TelegramCallbackResult.Stale;
        }

        StyleVisionApprovalDecision decision = parts[3] == "approve"
            ? StyleVisionApprovalDecision.Approve
            : StyleVisionApprovalDecision.Reject;
        StyleVisionApprovalUseCaseResult result = await styleVisionApprovalUseCase.ExecuteAsync(
            new StyleVisionApprovalCommand(sessionId, query.UserId, version, decision),
            cancellationToken);
        if (decision == StyleVisionApprovalDecision.Reject
            && styleProfileStore is not null
            && result is StyleVisionApprovalUseCaseResult.Applied or StyleVisionApprovalUseCaseResult.AlreadyApplied)
        {
            await styleProfileStore.CancelIntakeAsync(sessionId, query.UserId, cancellationToken);
        }

        string message = result switch
        {
            StyleVisionApprovalUseCaseResult.Applied when decision == StyleVisionApprovalDecision.Approve =>
                "Стоимость подтверждена. Продолжаю создание шаблона.",
            StyleVisionApprovalUseCaseResult.AlreadyApplied when decision == StyleVisionApprovalDecision.Approve =>
                "Стоимость уже подтверждена. Создание шаблона продолжается.",
            StyleVisionApprovalUseCaseResult.Applied or StyleVisionApprovalUseCaseResult.AlreadyApplied =>
                "Создание шаблона отменено.",
            StyleVisionApprovalUseCaseResult.AlreadyResolved => "Решение уже было принято.",
            StyleVisionApprovalUseCaseResult.Forbidden => "Это действие недоступно.",
            _ => "Запрос подтверждения устарел или уже закрыт."
        };
        await responder.SendTextAsync(query.ChatId, message, cancellationToken);
        return result switch
        {
            StyleVisionApprovalUseCaseResult.Applied
                or StyleVisionApprovalUseCaseResult.AlreadyApplied
                or StyleVisionApprovalUseCaseResult.AlreadyResolved => TelegramCallbackResult.Applied,
            StyleVisionApprovalUseCaseResult.Forbidden => TelegramCallbackResult.Forbidden,
            _ => TelegramCallbackResult.Stale
        };
    }

    /// <summary>Обрабатывает одно событие Telegram.</summary>
    public async Task HandleAsync(
        TelegramUpdate update,
        CancellationToken cancellationToken)
    {
        if (update.UserId != telegramOptions.AllowedUserId)
        {
            logger?.LogWarning("Rejected Telegram update from user {UserId}", update.UserId);
            return;
        }

        if (string.Equals(update.Text?.Trim(), "/start", StringComparison.OrdinalIgnoreCase))
        {
            await responder.SendAsync(
                update.ChatId,
                new TelegramReply(
                    "Отправьте до пяти видео и инструкцию, затем используйте /done.",
                    ReplyKeyboard:
                    [
                        ["Шаблоны"],
                        ["/done", "/cancel"]
                    ]),
                cancellationToken);
            return;
        }

        if (string.Equals(update.Text?.Trim(), "Шаблоны", StringComparison.OrdinalIgnoreCase))
        {
            await ShowStyleProfilesAsync(update, cancellationToken);
            return;
        }

        if (string.Equals(update.Text?.Trim(), "/cancel", StringComparison.OrdinalIgnoreCase))
        {
            StyleProfileIntakeSession? cancelProfileIntake = styleProfileStore is null
                ? null
                : await styleProfileStore.GetOpenIntakeAsync(update.UserId, cancellationToken);
            if (cancelProfileIntake is not null)
            {
                StyleProfileIntakeUpdateResult cancellation = await styleProfileStore!.CancelIntakeAsync(
                    cancelProfileIntake.SessionId, update.UserId, cancellationToken);
                await responder.SendTextAsync(
                    update.ChatId,
                    cancellation is StyleProfileIntakeUpdateResult.Updated
                        or StyleProfileIntakeUpdateResult.AlreadyApplied
                        ? "Добавление шаблона отменено."
                        : "Не удалось отменить добавление шаблона.",
                    cancellationToken);
                return;
            }

            IntakeCancellationResult result = await intakeStore.CancelAsync(
                update.UserId, update.ChatId, cancellationToken);
            if (result is IntakeCancellationResult.Cancelled cancelled)
            {
                foreach (string relativePath in cancelled.TemporaryRelativePaths)
                    DeleteIntakeFile(relativePath);
            }
            await responder.SendTextAsync(
                update.ChatId,
                result is IntakeCancellationResult.Cancelled
                    ? "Текущий набор видео отменён."
                    : "Открытого набора видео нет.",
                cancellationToken);
            return;
        }

        if (string.Equals(update.Text?.Trim(), "/cancel-job", StringComparison.OrdinalIgnoreCase))
        {
            await HandleJobCancellationAsync(update, cancellationToken);
            return;
        }

        if (update.Text?.StartsWith("/resend", StringComparison.OrdinalIgnoreCase) == true)
        {
            await HandleRepeatDeliveryAsync(update, cancellationToken);
            return;
        }

        if (update.Text?.StartsWith("/remount", StringComparison.OrdinalIgnoreCase) == true)
        {
            await HandleVariantChangeAsync(update, cancellationToken);
            return;
        }

        if (string.Equals(update.Text?.Trim(), "/done", StringComparison.OrdinalIgnoreCase))
        {
            await CompleteIntakeAsync(update, cancellationToken);
            return;
        }

        StyleProfileIntakeSession? profileIntake = styleProfileStore is null
            ? null
            : await styleProfileStore.GetOpenIntakeAsync(update.UserId, cancellationToken);

        if (profileIntake is not null && update.Media is null && !string.IsNullOrWhiteSpace(update.Text))
        {
            await HandleStyleProfileTextAsync(update, profileIntake, cancellationToken);
            return;
        }

        if (profileIntake is not null && update.Media is not null)
        {
            await HandleStyleProfileMediaAsync(update, update.Media, profileIntake, cancellationToken);
            return;
        }

        if (update.Media is not null)
        {
            await HandleMediaAsync(update, update.Media, cancellationToken);
            return;
        }

        if (update.Text?.Trim().StartsWith("/style", StringComparison.OrdinalIgnoreCase) == true)
        {
            await SetStyleAsync(update, cancellationToken);
            return;
        }

        if (update.Text?.Trim().StartsWith("/duration", StringComparison.OrdinalIgnoreCase) == true)
        {
            await SetDurationAsync(update, cancellationToken);
            return;
        }

        if (!string.IsNullOrWhiteSpace(update.Text))
        {
            IntakeSessionUpdateResult result = await intakeStore.SetInstructionAsync(
                update.UserId, update.ChatId, update.Text.Trim(), cancellationToken);
            await responder.SendTextAsync(
                update.ChatId,
                result is IntakeSessionUpdateResult.Updated
                    ? "Инструкция сохранена. После загрузки всех видео используйте /done."
                    : $"Не удалось сохранить инструкцию: {((IntakeSessionUpdateResult.Rejected)result).Code}",
                cancellationToken);
            return;
        }

        await responder.SendTextAsync(
            update.ChatId,
            "Отправьте видео, инструкцию или команду /done.",
            cancellationToken);
    }

    private async Task<TelegramCallbackResult> HandleStyleProfileCallbackAsync(
        TelegramCallbackQuery query,
        CancellationToken cancellationToken)
    {
        if (styleProfileStore is null)
            return TelegramCallbackResult.Stale;

        if (query.Data == "style-profile:add")
        {
            Guid sessionId = Guid.NewGuid();
            StartStyleProfileIntakeResult result = await styleProfileStore.StartIntakeAsync(
                sessionId, query.UserId, query.ChatId, cancellationToken);
            if (result is StartStyleProfileIntakeResult.Rejected rejected)
            {
                logger?.LogWarning(
                    "Style profile operation failed for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                    sessionId, null, "IntakeStart", rejected.Code, rejected.Message);
            }
            string message = result switch
            {
                StartStyleProfileIntakeResult.Started => "Введите название нового шаблона.",
                StartStyleProfileIntakeResult.Existing existing => DescribeStyleProfileIntakeStep(existing.Session),
                StartStyleProfileIntakeResult.Conflict conflict => DescribeStyleProfileIntakeStep(conflict.Current),
                StartStyleProfileIntakeResult.Rejected => "Не удалось начать добавление шаблона.",
                _ => "Не удалось начать добавление шаблона."
            };
            await responder.SendTextAsync(
                query.ChatId,
                message,
                cancellationToken);
            return result is StartStyleProfileIntakeResult.Rejected
                ? TelegramCallbackResult.Stale
                : TelegramCallbackResult.Applied;
        }

        if (query.Data == "style-profile:none")
        {
            SetActiveStyleProfileResult result = await styleProfileStore.SetActiveAsync(
                query.UserId, null, cancellationToken);
            if (result is SetActiveStyleProfileResult.Rejected rejected)
            {
                logger?.LogWarning(
                    "Style profile operation failed for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                    null, null, "Selection", rejected.Code, rejected.Message);
            }
            string message = result switch
            {
                SetActiveStyleProfileResult.Applied or SetActiveStyleProfileResult.AlreadyApplied => "Шаблон отключён.",
                SetActiveStyleProfileResult.Rejected => "Не удалось отключить шаблон.",
                _ => "Не удалось отключить шаблон."
            };
            await responder.SendTextAsync(query.ChatId, message, cancellationToken);
            return result is SetActiveStyleProfileResult.Applied or SetActiveStyleProfileResult.AlreadyApplied
                ? TelegramCallbackResult.Applied
                : TelegramCallbackResult.Stale;
        }

        const string selectPrefix = "style-profile:select:";
        if (query.Data.StartsWith(selectPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(query.Data[selectPrefix.Length..], "N", out Guid revisionGuid))
        {
            SetActiveStyleProfileResult result = await styleProfileStore.SetActiveAsync(
                query.UserId, new StyleProfileRevisionId(revisionGuid), cancellationToken);
            if (result is SetActiveStyleProfileResult.Rejected rejected)
            {
                logger?.LogWarning(
                    "Style profile operation failed for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                    null, null, "Selection", rejected.Code, rejected.Message);
            }
            string message = result switch
            {
                SetActiveStyleProfileResult.Applied or SetActiveStyleProfileResult.AlreadyApplied => "Шаблон выбран.",
                SetActiveStyleProfileResult.RevisionNotFound => "Шаблон больше недоступен.",
                SetActiveStyleProfileResult.Rejected => "Не удалось выбрать шаблон.",
                _ => "Не удалось выбрать шаблон."
            };
            await responder.SendTextAsync(query.ChatId, message, cancellationToken);
            return result is SetActiveStyleProfileResult.Applied or SetActiveStyleProfileResult.AlreadyApplied
                ? TelegramCallbackResult.Applied
                : TelegramCallbackResult.Stale;
        }

        return TelegramCallbackResult.Stale;
    }

    private static string DescribeStyleProfileIntakeStep(StyleProfileIntakeSession intake) =>
        intake.Status switch
        {
            StyleProfileIntakeStatus.AwaitingName => "Введите название нового шаблона.",
            StyleProfileIntakeStatus.AwaitingReferenceVideo => "Отправьте одно эталонное видео.",
            StyleProfileIntakeStatus.Analyzing => "Эталон уже принят и ожидает анализа.",
            _ => "Откройте раздел Шаблоны и начните добавление заново."
        };

    private async Task HandleStyleProfileTextAsync(
        TelegramUpdate update,
        StyleProfileIntakeSession intake,
        CancellationToken cancellationToken)
    {
        if (intake.Status == StyleProfileIntakeStatus.AwaitingName)
        {
            StyleProfileIntakeUpdateResult result = await styleProfileStore!.SetIntakeNameAsync(
                intake.SessionId, update.UserId, update.Text!.Trim(), cancellationToken);
            if (result is StyleProfileIntakeUpdateResult.Rejected rejected)
            {
                logger?.LogWarning(
                    "Style profile operation failed for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                    intake.SessionId, null, "IntakeName", rejected.Code, rejected.Message);
            }
            string message = result switch
            {
                StyleProfileIntakeUpdateResult.Updated or StyleProfileIntakeUpdateResult.AlreadyApplied =>
                    "Название сохранено. Отправьте одно эталонное видео.",
                StyleProfileIntakeUpdateResult.DuplicateName => "Шаблон с таким названием уже существует.",
                StyleProfileIntakeUpdateResult.Rejected => "Не удалось сохранить название.",
                _ => "Состояние добавления шаблона изменилось. Откройте раздел Шаблоны ещё раз."
            };
            await responder.SendTextAsync(update.ChatId, message, cancellationToken);
            return;
        }

        string statusMessage = intake.Status == StyleProfileIntakeStatus.AwaitingReferenceVideo
            ? "Отправьте одно эталонное видео или используйте /cancel."
            : "Эталон уже принят и ожидает анализа.";
        await responder.SendTextAsync(update.ChatId, statusMessage, cancellationToken);
    }

    private async Task HandleStyleProfileMediaAsync(
        TelegramUpdate update,
        TelegramMediaInput input,
        StyleProfileIntakeSession intake,
        CancellationToken cancellationToken)
    {
        if (intake.Status != StyleProfileIntakeStatus.AwaitingReferenceVideo)
        {
            await responder.SendTextAsync(update.ChatId, "Эталонное видео уже принято.", cancellationToken);
            return;
        }
        if (!MediaUploadPolicy.Accepts(input.MimeType, input.FileName))
        {
            await responder.SendTextAsync(update.ChatId, "Поддерживаются только видео MP4 или MOV с известным типом файла.", cancellationToken);
            return;
        }
        if (input.SizeBytes is long size && (size <= 0 || size > limitsOptions.MaxInputFileBytes))
        {
            await responder.SendTextAsync(update.ChatId, "Видео превышает допустимый размер.", cancellationToken);
            return;
        }

        string relativePath = $"style-profiles/intake/{intake.SessionId:N}/{Guid.NewGuid():N}.bin";
        long reservedBytes = input.SizeBytes ?? limitsOptions.MaxInputFileBytes;
        TelegramDownloadResult result = await downloader.DownloadAsync(
            input,
            relativePath,
            reservedBytes,
            (requiredBytes, _) => Task.FromResult<long?>(
                requiredBytes <= limitsOptions.MaxInputFileBytes ? requiredBytes : null),
            cancellationToken);
        if (result is TelegramDownloadResult.Rejected failure)
        {
            logger?.LogWarning("Style profile reference download rejected: {ErrorCode}", failure.Code);
            await responder.SendTextAsync(update.ChatId, "Не удалось принять эталонное видео.", cancellationToken);
            return;
        }

        TelegramDownloadedFile downloaded = ((TelegramDownloadResult.Succeeded)result).File;
        if (downloaded.SizeBytes <= 0 || downloaded.SizeBytes > limitsOptions.MaxInputFileBytes)
        {
            DeleteIntakeFile(downloaded.RelativePath);
            await responder.SendTextAsync(update.ChatId, "Фактический размер эталонного видео недопустим.", cancellationToken);
            return;
        }
        ArtifactRecord record = new(
            ArtifactId.New(),
            "StyleProfileReferenceVideo",
            downloaded.RelativePath,
            downloaded.Sha256,
            downloaded.SizeBytes,
            JsonSerializer.Serialize(new
            {
                telegram = new
                {
                    fileId = input.FileId,
                    fileUniqueId = input.FileUniqueId
                },
                durationMicroseconds = downloaded.DurationMicroseconds
            }),
            null,
            "telegram-style-profile-intake/1");
        ArtifactRegistrationResult registration = await artifactStore.RegisterAsync(record, cancellationToken);
        if (registration is ArtifactRegistrationResult.Rejected)
        {
            DeleteIntakeFile(downloaded.RelativePath);
            await responder.SendTextAsync(update.ChatId, "Не удалось сохранить эталонное видео.", cancellationToken);
            return;
        }
        ArtifactId artifactId = registration switch
        {
            ArtifactRegistrationResult.Created created => created.Record.ArtifactId,
            ArtifactRegistrationResult.Existing existing => existing.Record.ArtifactId,
            _ => throw new InvalidOperationException("Unknown artifact registration result.")
        };
        StyleProfileIntakeUpdateResult attachment = await styleProfileStore!.AttachReferenceAsync(
            intake.SessionId, update.UserId, artifactId, cancellationToken);
        if (attachment is StyleProfileIntakeUpdateResult.Rejected rejected)
        {
            logger?.LogWarning(
                "Style profile operation failed for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                intake.SessionId, null, "ReferenceAttachment", rejected.Code, rejected.Message);
        }
        if (attachment is not StyleProfileIntakeUpdateResult.Updated
            and not StyleProfileIntakeUpdateResult.AlreadyApplied)
        {
            DeleteIntakeFile(downloaded.RelativePath);
        }
        await responder.SendTextAsync(
            update.ChatId,
            attachment is StyleProfileIntakeUpdateResult.Updated or StyleProfileIntakeUpdateResult.AlreadyApplied
                ? "Эталон принят. Создаю шаблон."
                : "Не удалось привязать эталонное видео.",
            cancellationToken);
    }

    private async Task ShowStyleProfilesAsync(
        TelegramUpdate update,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<StyleProfileLibraryItem> profiles = styleProfileStore is null
            ? []
            : await styleProfileStore.ListLibraryAsync(update.UserId, cancellationToken);
        ActiveStyleProfileSelection? active = styleProfileStore is null
            ? null
            : await styleProfileStore.GetActiveAsync(update.UserId, cancellationToken);
        List<IReadOnlyList<TelegramInlineButton>> rows =
        [
            [new TelegramInlineButton("Добавить шаблон", "style-profile:add")]
        ];
        foreach (StyleProfileLibraryItem profile in profiles)
        {
            string marker = active?.RevisionId == profile.RevisionId ? "✓ " : string.Empty;
            rows.Add([new TelegramInlineButton(
                marker + profile.Name,
                $"style-profile:select:{profile.RevisionId.Value:N}")]);
        }
        rows.Add([new TelegramInlineButton(
            active is null ? "✓ Без шаблона" : "Без шаблона",
            "style-profile:none")]);

        await responder.SendAsync(
            update.ChatId,
            new TelegramReply(
                "Библиотека шаблонов. Выберите профиль или добавьте новый.",
                InlineKeyboard: rows),
            cancellationToken);
    }

    private async Task HandleVariantChangeAsync(
        TelegramUpdate update,
        CancellationToken cancellationToken)
    {
        string[] parts = update.Text?.Trim().Split(' ', 3, StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (parts.Length != 3 || !Guid.TryParse(parts[1], out Guid jobGuid)
            || string.IsNullOrWhiteSpace(parts[2]) || update.UpdateId <= 0)
        {
            await responder.SendTextAsync(
                update.ChatId,
                "Использование: /remount <jobId> <описание изменений>.",
                cancellationToken);
            return;
        }

        if (variantChangeUseCase is null || jobStateStore is null)
        {
            await responder.SendTextAsync(update.ChatId, "Изменение варианта сейчас недоступно.", cancellationToken);
            return;
        }

        JobId jobId = new(jobGuid);
        JobCreationRecord? job = await jobStateStore.GetAsync(jobId, cancellationToken);
        if (job is null)
        {
            await responder.SendTextAsync(update.ChatId, "Завершённое задание не найдено.", cancellationToken);
            return;
        }

        RequestVariantChangeResult result = await variantChangeUseCase.ExecuteAsync(
            new RequestVariantChangeCommand(
                jobId,
                job.VariantId,
                update.UserId,
                parts[2].Trim(),
                $"telegram:{update.UpdateId}"),
            cancellationToken);
        string message = result switch
        {
            RequestVariantChangeResult.Succeeded { WasCreated: true } =>
                "Создаю альтернативный вариант с указанными изменениями.",
            RequestVariantChangeResult.Succeeded =>
                "Этот запрос альтернативного варианта уже обрабатывается.",
            RequestVariantChangeResult.Forbidden => "Это задание принадлежит другому пользователю.",
            RequestVariantChangeResult.Stale => "Изменить можно только завершённый активный вариант.",
            _ => "Запрос изменения варианта некорректен."
        };
        await responder.SendTextAsync(update.ChatId, message, cancellationToken);
    }

    private void DeleteIntakeFile(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath)) return;
        string absolutePath = Path.GetFullPath(Path.Combine(
            workspaceRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar)));
        string relativeToRoot = Path.GetRelativePath(workspaceRoot, absolutePath);
        if (relativeToRoot.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relativeToRoot)) return;
        try
        {
            if (File.Exists(absolutePath)) File.Delete(absolutePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("Failed to delete a Telegram intake file: {ErrorType}", exception.GetType().Name);
        }
    }

    private async Task CompleteIntakeAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        IntakeCompletionResult result = await intakeStore.CompleteAsync(
            new IntakeCompletion(update.UserId, update.ChatId, Math.Max(1, update.UpdateId)),
            cancellationToken);
        string message;
        switch (result)
        {
            case IntakeCompletionResult.Created created:
                if (jobSignal is not null)
                {
                    await jobSignal.PublishAsync(created.JobId, cancellationToken);
                }
                message = "Задание принято. Начинаю обработку.";
                break;
            case IntakeCompletionResult.Existing:
                message = "Эта команда уже обработана. Продолжаю существующее задание.";
                break;
            case IntakeCompletionResult.Rejected rejected:
                message = $"Не удалось завершить набор: {rejected.Code}";
                break;
            default:
                throw new InvalidOperationException("Unknown intake completion result.");
        }

        await responder.SendTextAsync(update.ChatId, message, cancellationToken);
    }

    private async Task SetStyleAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        string value = update.Text!.Trim()["/style".Length..].Trim();
        RequestedReelsStyle? style = value.ToLowerInvariant() switch
        {
            "auto" => RequestedReelsStyle.Auto,
            "expert-clean" or "expertclean" => RequestedReelsStyle.ExpertClean,
            "dynamic-viral" or "dynamicviral" => RequestedReelsStyle.DynamicViral,
            "cinematic" => RequestedReelsStyle.Cinematic,
            "premium-ads" or "premiumads" => RequestedReelsStyle.PremiumAds,
            _ => null
        };
        if (style is null)
        {
            await responder.SendTextAsync(
                update.ChatId,
                "Стиль: auto, expert-clean, dynamic-viral, cinematic или premium-ads.",
                cancellationToken);
            return;
        }

        IntakeSessionUpdateResult result = await intakeStore.SetStyleAsync(
            update.UserId, update.ChatId, style.Value, cancellationToken);
        await responder.SendTextAsync(
            update.ChatId,
            result is IntakeSessionUpdateResult.Updated
                ? "Стиль сохранён."
                : $"Не удалось сохранить стиль: {((IntakeSessionUpdateResult.Rejected)result).Code}",
            cancellationToken);
    }

    private async Task SetDurationAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        string value = update.Text!.Trim()["/duration".Length..].Trim();
        if (!int.TryParse(value, out int durationSeconds) || durationSeconds is < 5 or > 60)
        {
            await responder.SendTextAsync(
                update.ChatId,
                "Длительность должна быть целым числом от 5 до 60 секунд.",
                cancellationToken);
            return;
        }

        IntakeSessionUpdateResult result = await intakeStore.SetDurationAsync(
            update.UserId, update.ChatId, durationSeconds, cancellationToken);
        await responder.SendTextAsync(
            update.ChatId,
            result is IntakeSessionUpdateResult.Updated
                ? "Длительность сохранена."
                : $"Не удалось сохранить длительность: {((IntakeSessionUpdateResult.Rejected)result).Code}",
            cancellationToken);
    }

    private async Task HandleJobCancellationAsync(
        TelegramUpdate update,
        CancellationToken cancellationToken)
    {
        if (cancelJobUseCase is null)
        {
            await responder.SendTextAsync(update.ChatId, "Отмена заданий пока недоступна.", cancellationToken);
            return;
        }

        JobCancellationResult result = await cancelJobUseCase.ExecuteAsync(update.UserId, cancellationToken);
        string message = result switch
        {
            JobCancellationResult.Requested requested =>
                $"Отмена задания на этапе {requested.Job.Progress.Stage} запрошена. Готовый файл не будет опубликован.",
            JobCancellationResult.AlreadyRequested already =>
                $"Отмена задания на этапе {already.Job.Progress.Stage} уже запрошена.",
            JobCancellationResult.UnsupportedStage unsupported =>
                $"Задание сейчас находится на этапе {unsupported.Stage}; отмена этой командой недоступна.",
            JobCancellationResult.NoActiveJob => "Активных заданий на Analysis или Rendering нет.",
            _ => "Не удалось обработать отмену задания."
        };
        await responder.SendTextAsync(update.ChatId, message, cancellationToken);
    }

    private async Task HandleRepeatDeliveryAsync(TelegramUpdate update, CancellationToken cancellationToken)
    {
        string[] parts = update.Text!.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (repeatDeliveryUseCase is null || parts.Length != 2 || !Guid.TryParse(parts[1], out Guid jobGuid) || update.UpdateId <= 0)
        {
            await responder.SendTextAsync(update.ChatId, "Используйте команду /resend <jobId> для повторной отправки готового ролика.", cancellationToken);
            return;
        }

        RepeatDeliveryResult result = await repeatDeliveryUseCase.ExecuteAsync(
            new RepeatDeliveryCommand(new JobId(jobGuid), update.UserId, update.UpdateId), cancellationToken);
        string message = result switch
        {
            RepeatDeliveryResult.Succeeded => "Готовый ролик отправлен повторно.",
            RepeatDeliveryResult.AlreadyProcessed => "Эта команда уже была обработана.",
            RepeatDeliveryResult.Rejected rejected when rejected.Code == "delivery.forbidden" => "Это задание недоступно для повторной отправки.",
            RepeatDeliveryResult.Rejected rejected when rejected.Code is "delivery.file_missing" or "delivery.final_missing" => "Готовый файл уже удалён и недоступен.",
            RepeatDeliveryResult.Rejected rejected when rejected.Code == "delivery.file_changed" => "Готовый файл изменён и не будет отправлен.",
            RepeatDeliveryResult.Rejected rejected when rejected.Code == "delivery.job_not_completed" => "Задание ещё не завершено.",
            RepeatDeliveryResult.Rejected rejected when rejected.Code == "delivery.unknown_result" => "Статус предыдущей доставки неясен: Telegram мог принять ролик. Повторная отправка заблокирована; требуется ручная проверка владельцем.",
            _ => "Не удалось повторно отправить ролик."
        };
        await responder.SendTextAsync(update.ChatId, message, cancellationToken);
    }

    private async Task HandleMediaAsync(
        TelegramUpdate update,
        TelegramMediaInput input,
        CancellationToken cancellationToken)
    {
        if (!MediaUploadPolicy.Accepts(input.MimeType, input.FileName))
        {
            await responder.SendTextAsync(update.ChatId, "Поддерживаются только видео MP4 или MOV с известным типом файла.", cancellationToken);
            return;
        }
        if (input.SizeBytes is long size && size > limitsOptions.MaxInputFileBytes)
        {
            await responder.SendTextAsync(
                update.ChatId,
                "Видео превышает допустимый размер.",
                cancellationToken);
            return;
        }

        long messageId = Math.Max(1, update.UpdateId);
        string relativePath = $"jobs/intake/{Guid.NewGuid():N}/original.bin";
        IntakeReservationResult reservation = await intakeStore.ReserveAsync(
            new IntakeReservation(
                update.UserId,
                update.ChatId,
                messageId,
                input.FileUniqueId,
                input.SizeBytes,
                limitsOptions.MaxInputFileBytes,
                relativePath + ".tmp"),
            cancellationToken);
        if (reservation is IntakeReservationResult.Duplicate)
        {
            await responder.SendTextAsync(update.ChatId, "Это видео уже добавлено.", cancellationToken);
            return;
        }
        if (reservation is IntakeReservationResult.Rejected reservationRejected)
        {
            await responder.SendTextAsync(
                update.ChatId,
                $"Не удалось зарезервировать видео: {reservationRejected.Code}",
                cancellationToken);
            return;
        }

        IntakeReservationResult.Reserved reserved = (IntakeReservationResult.Reserved)reservation;
        TelegramDownloadResult result = await downloader.DownloadAsync(
            input,
            relativePath,
            reserved.ReservedBytes,
            (requiredBytes, token) => requiredBytes > limitsOptions.MaxInputFileBytes
                ? Task.FromResult<long?>(null)
                : intakeStore.TryExpandReservationAsync(
                    reserved.SessionId, messageId, requiredBytes, token),
            cancellationToken);
        if (result is TelegramDownloadResult.Rejected failure)
        {
            await intakeStore.FailAsync(reserved.SessionId, messageId, failure.Code, cancellationToken);
            logger?.LogWarning("Telegram download rejected: {ErrorCode}", failure.Code);
            await responder.SendTextAsync(update.ChatId, "Не удалось принять видео: проверьте формат и размер или повторите позже.", cancellationToken);
            return;
        }
        TelegramDownloadedFile downloaded = ((TelegramDownloadResult.Succeeded)result).File;
        if (downloaded.SizeBytes > limitsOptions.MaxInputFileBytes)
        {
            await intakeStore.FailAsync(
                reserved.SessionId,
                messageId,
                "intake.file_limit_exceeded",
                cancellationToken);
            DeleteIntakeFile(downloaded.RelativePath);
            await responder.SendTextAsync(
                update.ChatId,
                "Фактический размер скачанного видео превышает допустимый лимит.",
                cancellationToken);
            return;
        }

        ArtifactId artifactId = ArtifactId.New();
        ArtifactRecord record = new(
            artifactId,
            "OriginalVideo",
            downloaded.RelativePath,
            downloaded.Sha256,
            downloaded.SizeBytes,
            JsonSerializer.Serialize(new
            {
                telegram = new
                {
                    fileId = input.FileId,
                    fileUniqueId = input.FileUniqueId
                }
            }),
            null,
            "telegram-intake/1");

        ArtifactRegistrationResult registration = await artifactStore.RegisterAsync(
            record,
            cancellationToken);
        if (registration is ArtifactRegistrationResult.Rejected)
        {
            await intakeStore.FailAsync(
                reserved.SessionId,
                messageId,
                "intake.artifact_registration_failed",
                cancellationToken);
            DeleteIntakeFile(downloaded.RelativePath);
            logger?.LogWarning(
                "Telegram Artifact registration rejected for user {UserId}",
                update.UserId);
            await responder.SendTextAsync(
                update.ChatId,
                "Не удалось сохранить видео. Попробуйте ещё раз.",
                cancellationToken);
            return;
        }

        ArtifactRecord stored = registration switch
        {
            ArtifactRegistrationResult.Created created => created.Record,
            ArtifactRegistrationResult.Existing existing => existing.Record,
            _ => throw new InvalidOperationException("Unknown Artifact registration result.")
        };
        IntakeAcceptanceResult acceptance = await intakeStore.AcceptAsync(
            new IntakeAcceptance(
                reserved.SessionId,
                messageId,
                stored.ArtifactId,
                downloaded.Sha256,
                downloaded.SizeBytes,
                downloaded.DurationMicroseconds),
            cancellationToken);
        if (acceptance is IntakeAcceptanceResult.Rejected)
            DeleteIntakeFile(downloaded.RelativePath);
        await responder.SendTextAsync(
            update.ChatId,
            acceptance is IntakeAcceptanceResult.Accepted
                ? "Видео получено. Добавьте ещё видео или инструкцию, затем используйте /done."
                : $"Не удалось добавить видео: {((IntakeAcceptanceResult.Rejected)acceptance).Code}",
            cancellationToken);
    }
}
