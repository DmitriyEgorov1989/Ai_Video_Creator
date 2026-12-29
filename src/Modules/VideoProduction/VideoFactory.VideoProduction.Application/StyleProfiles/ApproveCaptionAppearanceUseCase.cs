using VideoFactory.VideoProduction.Domain.StyleProfiles;

namespace VideoFactory.VideoProduction.Application.StyleProfiles;

/// <summary>Публикует подтверждённое владельцем оформление без облачного анализа.</summary>
/// <param name="store">Хранилище ревизий; null недопустим.</param>
/// <param name="publisher">Публикатор неизменяемых артефактов; null недопустим.</param>
public sealed class ApproveCaptionAppearanceUseCase(IStyleProfileStore store, IStyleProfileArtifactPublisher publisher)
{
    /// <summary>Проверяет владельца и пробник, публикует и выбирает новую ревизию.</summary>
    /// <param name="operationId">Стабильный идентификатор операции.</param>
    /// <param name="ownerId">Владелец из доверенной конфигурации.</param>
    /// <param name="baseRevisionId">Базовая ревизия.</param>
    /// <param name="appearance">Подтверждённое оформление; null недопустим.</param>
    /// <param name="verifiedPreviewSha256">Фактически вычисленный SHA-256 пробника; null недопустим.</param>
    /// <param name="cancellationToken">Токен отмены.</param>
    /// <returns>Типизированный итог публикации; null не возвращается.</returns>
    public async Task<PublishStyleProfileRevisionResult> ExecuteAsync(Guid operationId, long ownerId,
        StyleProfileRevisionId baseRevisionId, CaptionAppearance appearance, string verifiedPreviewSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(publisher);
        ArgumentNullException.ThrowIfNull(appearance);
        cancellationToken.ThrowIfCancellationRequested();
        if (operationId == Guid.Empty || ownerId <= 0 || baseRevisionId.IsEmpty
            || appearance.OwnerApproval is not { } approval
            || !string.Equals(approval.PreviewSha256, verifiedPreviewSha256, StringComparison.OrdinalIgnoreCase))
            return new PublishStyleProfileRevisionResult.Rejected("style_profile.approval_invalid", "Owner approval must match the verified preview bytes.");
        var basis = await store.GetRevisionAsync(ownerId, baseRevisionId, cancellationToken);
        if (basis?.Profile.ReferenceAnalysis is null)
            return new PublishStyleProfileRevisionResult.Rejected("style_profile.revision_not_found", "An owned V3/V4 base revision is required.");
        byte[] identity = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"caption-owner-approval:{basis.Profile.Id}:{baseRevisionId}:{operationId:N}"));
        StyleProfile profile = new(basis.Profile, new StyleProfileRevisionId(new Guid(identity.AsSpan(0, 16))), appearance);
        var artifact = await publisher.PublishAsync(operationId, ownerId, profile, basis.ReferenceArtifactId, cancellationToken);
        return artifact switch
        {
            StyleProfileArtifactPublicationResult.Published published => await store.PublishOwnerApprovedAsync(
                operationId, ownerId, baseRevisionId, profile, published.ArtifactId, cancellationToken),
            StyleProfileArtifactPublicationResult.Failed failed => new PublishStyleProfileRevisionResult.Rejected(failed.ErrorCode, failed.ErrorMessage),
            StyleProfileArtifactPublicationResult.Cancelled cancelled => new PublishStyleProfileRevisionResult.Rejected(cancelled.ErrorCode, cancelled.ErrorMessage),
            _ => new PublishStyleProfileRevisionResult.Rejected("style_profile.publish_failed", "Unsupported artifact publication result.")
        };
    }
}
