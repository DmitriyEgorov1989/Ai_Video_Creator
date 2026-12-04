namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Задаёт решение владельца по стоимости vision-вызова.</summary>
/// <param name="IntakeSessionId">Непустой идентификатор intake-сессии.</param>
/// <param name="TelegramUserId">Положительный идентификатор владельца Telegram.</param>
/// <param name="Version">Положительная версия подтверждения.</param>
/// <param name="Decision">Решение владельца.</param>
public sealed record StyleVisionApprovalCommand(
    Guid IntakeSessionId,
    long TelegramUserId,
    int Version,
    StyleVisionApprovalDecision Decision);

/// <summary>Определяет причину отклонения некорректного решения.</summary>
public enum StyleVisionApprovalErrorCode
{
    /// <summary>Идентификатор intake-сессии пуст.</summary>
    InvalidIntakeSessionId,

    /// <summary>Идентификатор Telegram-пользователя не является положительным.</summary>
    InvalidTelegramUserId,

    /// <summary>Версия подтверждения не является положительной.</summary>
    InvalidVersion,

    /// <summary>Решение не входит в поддерживаемый набор.</summary>
    InvalidDecision
}

/// <summary>Представляет ожидаемый результат решения по стоимости vision-вызова.</summary>
public abstract record StyleVisionApprovalUseCaseResult
{
    /// <summary>Решение применено впервые.</summary>
    /// <param name="Approval">Разрешённый snapshot; <see langword="null"/> недопустим.</param>
    public sealed record Applied(StyleVisionApproval Approval) : StyleVisionApprovalUseCaseResult;

    /// <summary>То же решение уже было применено.</summary>
    /// <param name="Approval">Ранее разрешённый snapshot; <see langword="null"/> недопустим.</param>
    public sealed record AlreadyApplied(StyleVisionApproval Approval) : StyleVisionApprovalUseCaseResult;

    /// <summary>Для этой версии ранее применено другое решение.</summary>
    /// <param name="Approval">Ранее разрешённый snapshot; <see langword="null"/> недопустим.</param>
    public sealed record AlreadyResolved(StyleVisionApproval Approval) : StyleVisionApprovalUseCaseResult;

    /// <summary>Подтверждение отсутствует или его версия устарела.</summary>
    public sealed record Stale : StyleVisionApprovalUseCaseResult;

    /// <summary>Пользователь не является владельцем подтверждения.</summary>
    public sealed record Forbidden : StyleVisionApprovalUseCaseResult;

    /// <summary>Запрос не прошёл локальную проверку.</summary>
    /// <param name="ErrorCode">Типизированная причина отклонения.</param>
    public sealed record Invalid(StyleVisionApprovalErrorCode ErrorCode) : StyleVisionApprovalUseCaseResult;
}

/// <summary>Идемпотентно применяет решение владельца по стоимости vision-вызова.</summary>
public sealed class StyleVisionApprovalUseCase
{
    private readonly IStyleVisionApprovalStore store;

    /// <summary>Создаёт сценарий решения по стоимости.</summary>
    /// <param name="store">Хранилище подтверждений; <see langword="null"/> недопустимо.</param>
    public StyleVisionApprovalUseCase(IStyleVisionApprovalStore store)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Проверяет запрос и идемпотентно применяет approve или reject.</summary>
    /// <param name="command">Решение владельца; <see langword="null"/> недопустимо.</param>
    /// <param name="cancellationToken">Токен отмены операции.</param>
    /// <returns>Типизированный результат применения решения.</returns>
    public async Task<StyleVisionApprovalUseCaseResult> ExecuteAsync(
        StyleVisionApprovalCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        StyleVisionApprovalErrorCode? error = Validate(command);
        if (error is not null)
        {
            return new StyleVisionApprovalUseCaseResult.Invalid(error.Value);
        }

        bool applied = await store.ResolveAsync(
            command.IntakeSessionId,
            command.TelegramUserId,
            command.Version,
            command.Decision,
            cancellationToken);
        StyleVisionApproval? approval = await store.FindAsync(command.IntakeSessionId, cancellationToken);

        if (approval is null || approval.Version != command.Version)
        {
            return new StyleVisionApprovalUseCaseResult.Stale();
        }

        if (approval.TelegramUserId != command.TelegramUserId)
        {
            return new StyleVisionApprovalUseCaseResult.Forbidden();
        }

        if (applied)
        {
            return new StyleVisionApprovalUseCaseResult.Applied(approval);
        }

        bool sameDecision = approval.Status == StyleVisionApprovalStatus.Approved
            && command.Decision == StyleVisionApprovalDecision.Approve
            || approval.Status == StyleVisionApprovalStatus.Rejected
            && command.Decision == StyleVisionApprovalDecision.Reject;
        return sameDecision
            ? new StyleVisionApprovalUseCaseResult.AlreadyApplied(approval)
            : new StyleVisionApprovalUseCaseResult.AlreadyResolved(approval);
    }

    private static StyleVisionApprovalErrorCode? Validate(StyleVisionApprovalCommand command)
    {
        if (command.IntakeSessionId == Guid.Empty)
        {
            return StyleVisionApprovalErrorCode.InvalidIntakeSessionId;
        }

        if (command.TelegramUserId <= 0)
        {
            return StyleVisionApprovalErrorCode.InvalidTelegramUserId;
        }

        if (command.Version <= 0)
        {
            return StyleVisionApprovalErrorCode.InvalidVersion;
        }

        return Enum.IsDefined(command.Decision)
            ? null
            : StyleVisionApprovalErrorCode.InvalidDecision;
    }
}
