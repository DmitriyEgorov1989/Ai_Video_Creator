using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VideoFactory.VideoProduction.Application.StyleProfiles;

namespace VideoFactory.Bot.Telegram;

/// <summary>Восстанавливает и последовательно выполняет создание профилей стиля.</summary>
public class StyleProfileCreationWorker : BackgroundService
{
    private static readonly TimeSpan DefaultPollingInterval = TimeSpan.FromSeconds(1);
    private readonly IStyleProfileStore store;
    private readonly CreateStyleProfileUseCase? useCase;
    private readonly IStyleVisionApprovalStore? approvalStore;
    private readonly ITelegramResponder responder;
    private readonly ILogger<StyleProfileCreationWorker> logger;
    private readonly TimeSpan pollingInterval;
    private readonly HashSet<(Guid SessionId, int Version)> announcedApprovals = [];
    private readonly HashSet<Guid> announcedUnknownResults = [];

    /// <summary>Создаёт worker восстановления intake-сессий.</summary>
    /// <param name="store">Устойчивое хранилище intake; не <see langword="null"/>.</param>
    /// <param name="useCase">Сценарий создания профиля; не <see langword="null"/>.</param>
    /// <param name="responder">Telegram responder; не <see langword="null"/>.</param>
    /// <param name="logger">Structured logger; не <see langword="null"/>.</param>
    /// <param name="pollingInterval">Интервал polling или <see langword="null"/> для одной секунды.</param>
    public StyleProfileCreationWorker(
        IStyleProfileStore store,
        CreateStyleProfileUseCase useCase,
        IStyleVisionApprovalStore approvalStore,
        ITelegramResponder responder,
        ILogger<StyleProfileCreationWorker> logger,
        TimeSpan? pollingInterval = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.useCase = useCase ?? throw new ArgumentNullException(nameof(useCase));
        this.approvalStore = approvalStore ?? throw new ArgumentNullException(nameof(approvalStore));
        this.responder = responder ?? throw new ArgumentNullException(nameof(responder));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.pollingInterval = pollingInterval ?? DefaultPollingInterval;
        if (this.pollingInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollingInterval));
    }

    /// <summary>Создаёт тестовый seam с переопределённым выполнением use case.</summary>
    protected StyleProfileCreationWorker(
        IStyleProfileStore store,
        ITelegramResponder responder,
        ILogger<StyleProfileCreationWorker> logger,
        IStyleVisionApprovalStore? approvalStore = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.responder = responder ?? throw new ArgumentNullException(nameof(responder));
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.approvalStore = approvalStore;
        pollingInterval = DefaultPollingInterval;
    }

    /// <summary>Выполняет один последовательный проход по восстанавливаемым intake-сессиям.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<StyleProfileIntakeSession> intakes =
            await store.ListRecoverableIntakesAsync(cancellationToken);
        foreach (StyleProfileIntakeSession intake in intakes)
        {
            if (intake.Status != StyleProfileIntakeStatus.Analyzing)
                continue;

            if (approvalStore is not null)
            {
                try
                {
                    StyleVisionApproval? approval = await approvalStore.FindAsync(
                        intake.SessionId, cancellationToken);
                    if (approval?.Status == StyleVisionApprovalStatus.Rejected)
                    {
                        RemoveAnnouncedApprovals(intake.SessionId);
                        await store.CancelIntakeAsync(
                            intake.SessionId, intake.TelegramUserId, cancellationToken);
                        continue;
                    }
                    if (approval?.Status == StyleVisionApprovalStatus.Pending
                        && announcedApprovals.Any(item => item.SessionId == intake.SessionId))
                        continue;
                    if (approval?.Status != StyleVisionApprovalStatus.Pending)
                        RemoveAnnouncedApprovals(intake.SessionId);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogError(
                        exception,
                        "Unexpected style profile approval recovery failure for {SessionId} {ProfileId} at {Stage}",
                        intake.SessionId, null, "ApprovalRecovery");
                    continue;
                }
            }

            try
            {
                CreateStyleProfileResult result = await ExecuteCreationAsync(
                    new CreateStyleProfileCommand(intake.SessionId, intake.TelegramUserId),
                    cancellationToken);
                await HandleResultAsync(intake, result, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(
                    exception,
                    "Unexpected style profile worker failure for {SessionId} {ProfileId} at {Stage}",
                    intake.SessionId, null, "Orchestration");
            }
        }
    }

    /// <summary>Выполняет application use case; переопределяется только изолированными тестами worker.</summary>
    protected virtual Task<CreateStyleProfileResult> ExecuteCreationAsync(
        CreateStyleProfileCommand command,
        CancellationToken cancellationToken) => useCase!.ExecuteAsync(command, cancellationToken);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceAsync(stoppingToken);
            await Task.Delay(pollingInterval, stoppingToken);
        }
    }

    private static string CompletionText(StyleProfileIntakeSession intake, VideoFactory.VideoProduction.Domain.StyleProfiles.StyleProfile profile)
    {
        string text = intake.BaseRevisionId is null ? "Шаблон создан и выбран." : "Шаблон обновлён и выбран.";
        if (profile.SchemaVersion >= 4 && profile.CaptionAppearance is null)
            return text + " Оформление субтитров не распознано: будет использован стандартный вариант.";
        return profile.CaptionAppearance?.FontIsApproximate == true
            ? text + " Шрифт подобран приблизительно по референсу." : text;
    }

    private async Task HandleResultAsync(
        StyleProfileIntakeSession intake,
        CreateStyleProfileResult result,
        CancellationToken cancellationToken)
    {
        switch (result)
        {
            case CreateStyleProfileResult.Created created:
                RemoveAnnouncedApprovals(intake.SessionId);
                logger.LogInformation(
                    "Style profile creation completed for {SessionId} {ProfileId} at {Stage}",
                    intake.SessionId, created.Profile.Id, "Completed");
                await responder.SendTextAsync(
                    intake.TelegramChatId, CompletionText(intake, created.Revision.Profile), cancellationToken);
                break;
            case CreateStyleProfileResult.Existing existing:
                RemoveAnnouncedApprovals(intake.SessionId);
                logger.LogInformation(
                    "Style profile creation restored for {SessionId} {ProfileId} at {Stage}",
                    intake.SessionId, existing.Profile.Id, "Completed");
                await responder.SendTextAsync(
                    intake.TelegramChatId, CompletionText(intake, existing.Revision.Profile), cancellationToken);
                break;
            case CreateStyleProfileResult.CostApprovalRequired approval:
                if (announcedApprovals.Contains((intake.SessionId, approval.ApprovalVersion)))
                    break;
                await responder.SendAsync(
                    intake.TelegramChatId,
                    new TelegramReply(
                        $"Для анализа шаблона требуется подтверждение стоимости. "
                        + $"Оценка: {Usd(approval.Estimate.EstimatedCostUsd)}, "
                        + $"уже потрачено: {Usd(approval.AccumulatedActualCostUsd)}, "
                        + $"лимит: {Usd(approval.CostLimitUsd)}. Продолжить?",
                        InlineKeyboard:
                        [
                            [
                                new TelegramInlineButton(
                                    "Подтвердить",
                                    $"style-profile-cost:{intake.SessionId:N}:{approval.ApprovalVersion}:approve"),
                                new TelegramInlineButton(
                                    "Отклонить",
                                    $"style-profile-cost:{intake.SessionId:N}:{approval.ApprovalVersion}:reject")
                            ]
                        ]),
                    cancellationToken);
                announcedApprovals.Add((intake.SessionId, approval.ApprovalVersion));
                break;
            case CreateStyleProfileResult.Failed failed:
                RemoveAnnouncedApprovals(intake.SessionId);
                logger.LogError(
                    "Style profile creation failed for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                    intake.SessionId, null, "Analysis", failed.ErrorCode, failed.ErrorMessage);
                await store.FailIntakeAsync(
                    intake.SessionId, intake.TelegramUserId, failed.ErrorCode, failed.ErrorMessage, cancellationToken);
                await responder.SendTextAsync(
                    intake.TelegramChatId, "Не удалось создать шаблон. Попробуйте ещё раз.", cancellationToken);
                break;
            case CreateStyleProfileResult.UnknownResult unknown:
                if (announcedUnknownResults.Add(intake.SessionId))
                {
                    logger.LogWarning(
                        "Style profile creation requires reconciliation for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                        intake.SessionId, null, "Analysis", unknown.ErrorCode, unknown.ErrorMessage);
                    await responder.SendTextAsync(
                        intake.TelegramChatId,
                        "Результат анализа шаблона неизвестен. Автоматический повтор остановлен; требуется ручная проверка.",
                        cancellationToken);
                }
                break;
            case CreateStyleProfileResult.Cancelled cancelled:
                RemoveAnnouncedApprovals(intake.SessionId);
                logger.LogWarning(
                    "Style profile creation cancelled for {SessionId} {ProfileId} at {Stage}: {ErrorCode} {Diagnostic}",
                    intake.SessionId, null, "Analysis", cancelled.ErrorCode, cancelled.ErrorMessage);
                await store.CancelIntakeAsync(
                    intake.SessionId, intake.TelegramUserId, cancellationToken);
                break;
        }
    }

    private static string Usd(decimal value) =>
        "$" + value.ToString("0.00##", CultureInfo.InvariantCulture);

    private void RemoveAnnouncedApprovals(Guid sessionId)
    {
        announcedApprovals.RemoveWhere(item => item.SessionId == sessionId);
        announcedUnknownResults.Remove(sessionId);
    }
}
