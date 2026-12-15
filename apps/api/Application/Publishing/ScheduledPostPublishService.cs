using Api.Application.Scheduling;
using Api.Application.Security;
using Api.Application.SocialAccounts;
using Api.Domain.Enums;

namespace Api.Application.Publishing;

public enum PublishOutcome
{
    /// <summary>The platform accepted the post and the post is now Published.</summary>
    Published = 1,

    /// <summary>The attempt failed. The post stays Scheduled and is retried.</summary>
    Failed = 2,

    /// <summary>The post was not publishable, so no platform call was made.</summary>
    Skipped = 3
}

public sealed record PublishAttemptResult(
    Guid ContentPostId,
    PublishOutcome Outcome,
    PublishFailureReason? FailureReason,
    string? ExternalPostId);

public interface IScheduledPostPublishService
{
    Task<PublishAttemptResult> PublishAsync(
        ScheduledPostCandidate candidate,
        DateTime claimedAt,
        CancellationToken cancellationToken);
}

/// <summary>
/// Publishes a claimed, due content post through the workspace's connected
/// social account.
/// </summary>
/// <remarks>
/// Failure never changes the post's status. The post stays Scheduled with a
/// recorded <see cref="Api.Domain.Enums.PublishFailureReason"/>, and that
/// reason parks it:
/// <see cref="Api.Application.Scheduling.IScheduledPostStore.FindDueAsync"/>
/// and <see cref="Api.Application.Scheduling.IScheduledPostStore.TryClaimAsync"/>
/// both exclude rows whose reason is non-null, so a failed post is not
/// retried automatically. The user clears the reason by rescheduling,
/// cancelling, or invoking publish-now, each of which already nulls the
/// reason in its own atomic conditional write.
///
/// Duplicate-publish safety is a separate concern, handled by a write-ahead
/// marker, <see cref="Api.Domain.Entities.ContentPost.PublishAttemptStartedAt"/>,
/// set the instant before the platform call. A failure that proves the
/// platform did not accept the post (authentication rejected, pre-flight
/// checks) clears the marker so a later reschedule starts cleanly; a failure
/// whose outcome cannot be confirmed (provider unavailable, unparseable 2xx,
/// uncategorised exception, claim lost after a successful request) leaves
/// the marker set so the user is told the post may already have been
/// published. The guarantee is at-most-once publish with a visible unknown
/// state, not exactly-once.
/// </remarks>
public sealed class ScheduledPostPublishService(
    IScheduledPostStore store,
    ISocialPlatformPublisherResolver publisherResolver,
    ISocialCredentialProtector protector,
    ILogger<ScheduledPostPublishService> logger) : IScheduledPostPublishService
{
    public async Task<PublishAttemptResult> PublishAsync(
        ScheduledPostCandidate candidate,
        DateTime claimedAt,
        CancellationToken cancellationToken)
    {
        var postId = candidate.ContentPostId;
        var payload = await store.GetPublishPayloadAsync(postId, cancellationToken);
        if (payload is null)
        {
            logger.LogWarning(
                "Content post {ContentPostId} disappeared before it could be published.",
                postId);

            return Skipped(postId, PublishFailureReason.ContentPostNotScheduled);
        }

        // Defence in depth: the claim already requires Scheduled, but the final
        // decision is re-checked against the row actually loaded.
        if (payload.Status != ContentPostStatus.Scheduled)
        {
            logger.LogWarning(
                "Content post {ContentPostId} is {Status}, not Scheduled, so it was not published.",
                postId,
                payload.Status);

            return Skipped(postId, PublishFailureReason.ContentPostNotScheduled);
        }

        ISocialPlatformPublisher publisher;
        try
        {
            publisher = publisherResolver.Get(payload.Platform);
        }
        catch (UnsupportedSocialPlatformException)
        {
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.PlatformNotSupported,
                $"no publisher exists for platform {payload.Platform}",
                clearAttemptMarker: false,
                cancellationToken);
        }

        if (!publisher.IsConfigured)
        {
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.PlatformNotConfigured,
                $"platform {payload.Platform} has no client configuration",
                clearAttemptMarker: false,
                cancellationToken);
        }

        var accounts = await store.FindPublishAccountsAsync(
            payload.WorkspaceId,
            payload.Platform,
            cancellationToken);

        var selection = ConnectedSocialAccountSelector.Select(accounts, DateTime.UtcNow);
        if (!selection.HasAccount)
        {
            return await FailForAccountAsync(
                candidate,
                claimedAt,
                selection.Outcome,
                accounts.Count,
                payload,
                cancellationToken);
        }

        var account = selection.Account!;

        // The account query is already workspace scoped, so this cannot fail
        // today. It is checked because publishing to another workspace's account
        // is the worst possible outcome and must not pass silently.
        if (account.WorkspaceId != payload.WorkspaceId || account.Platform != payload.Platform)
        {
            logger.LogError(
                "Refusing to publish content post {ContentPostId} through social account " +
                "{SocialAccountId}, which is not owned by workspace {WorkspaceId} for " +
                "platform {Platform}.",
                postId,
                account.SocialAccountId,
                payload.WorkspaceId,
                payload.Platform);

            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.SocialAccountNotFound,
                "the resolved account is not owned by the post's workspace",
                clearAttemptMarker: false,
                cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(account.AccessTokenEncrypted))
        {
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.CredentialsUnavailable,
                $"social account {account.SocialAccountId} has no stored access token",
                clearAttemptMarker: false,
                cancellationToken);
        }

        if (account.TokenExpiresAt is { } expiresAt && expiresAt <= DateTime.UtcNow)
        {
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.CredentialsExpired,
                $"social account {account.SocialAccountId} expired at {expiresAt:O}",
                clearAttemptMarker: false,
                cancellationToken);
        }

        string accessToken;
        try
        {
            accessToken = protector.UnprotectAccessToken(account.AccessTokenEncrypted);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A key ring that no longer matches the stored ciphertext, for
            // example. The exception may describe key material, so it is
            // reported by type only and never logged.
            logger.LogWarning(
                "Stored credentials for social account {SocialAccountId} could not be " +
                "decrypted ({DecryptionFailure}). The account must be reconnected.",
                account.SocialAccountId,
                exception.GetType().Name);

            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.CredentialsUnavailable,
                $"stored credentials for social account {account.SocialAccountId} could not be decrypted",
                clearAttemptMarker: false,
                cancellationToken);
        }

        var text = SocialPostComposer.Compose(
            payload.Content,
            payload.CallToAction,
            payload.Hashtags);

        // Write-ahead marker: set the instant before the platform call, so a
        // crash between the call and its result cannot be followed by a second
        // attempt. The row-level guard is in TryBeginPublishAttemptAsync, which
        // writes only while this worker still holds the claim and no earlier
        // attempt left a marker. A second worker with the same claim is
        // impossible by TryClaimAsync's atomicity, so a false return here
        // either means the claim was lost or a previous attempt was ambiguous.
        var attemptStartedAt = DateTime.UtcNow;
        if (!await store.TryBeginPublishAttemptAsync(
                postId,
                claimedAt,
                attemptStartedAt,
                cancellationToken))
        {
            // Two reasons this can fail: the claim was lost to another worker,
            // or an earlier attempt already left the marker set (a worker
            // crashed between the marker write and recording an outcome).
            // Either way the platform must not be called. Fail through the
            // common path so the row either gets an OutcomeUnknown reason
            // (stranded case) or degrades to PublishClaimLost (claim-lost case,
            // when FailAsync's conditional write affects zero rows).
            logger.LogWarning(
                "Content post {ContentPostId} could not be marked as a publish " +
                "attempt in progress: the claim was lost, or an earlier attempt " +
                "left an unresolved outcome marker. Recording an unknown outcome.",
                postId);

            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.OutcomeUnknown,
                "an earlier publish attempt left an unresolved outcome marker",
                clearAttemptMarker: false,
                cancellationToken);
        }

        SocialPublishResult published;
        try
        {
            published = await publisher.PublishAsync(
                accessToken,
                new SocialPublishRequest(text, account.PlatformAccountId),
                cancellationToken);
        }
        catch (SocialProviderAuthenticationException)
        {
            // Definite: the platform refused the credentials before accepting
            // any content, so no post was created. Clearing the marker lets
            // the user reconnect and the post be retried.
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.CredentialsRejected,
                $"platform {payload.Platform} rejected the stored credentials",
                clearAttemptMarker: true,
                cancellationToken);
        }
        catch (SocialProviderUnavailableException)
        {
            // Ambiguous: a timeout, rate limit or 5xx can follow a publish the
            // platform did in fact accept. The marker stays set so the post is
            // not retried automatically and the user can verify the account.
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.OutcomeUnknown,
                $"platform {payload.Platform} did not confirm the publish outcome (provider unavailable)",
                clearAttemptMarker: false,
                cancellationToken);
        }
        catch (SocialProviderRequestException)
        {
            // Ambiguous: this includes a 2xx whose body could not be parsed,
            // which is the classic "the post was created but we did not learn
            // the id" case. Treated conservatively, same as a transient outage.
            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.OutcomeUnknown,
                $"platform {payload.Platform} returned an unreadable response, so the outcome is unknown",
                clearAttemptMarker: false,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Catch-all for anything not mapped to a typed provider exception:
            // HttpClient timeout surfaces as TaskCanceledException, a socket
            // reset as HttpRequestException, and either can leave the platform
            // in an undefined state. Without this the exception would bubble
            // to the worker loop, leaving the row stranded with the marker set
            // but no reason. The exception message is not logged because it
            // can describe internal URLs or request state.
            logger.LogWarning(
                "Content post {ContentPostId} on {Platform} failed with an uncategorised " +
                "publisher exception ({ExceptionType}); recording as OutcomeUnknown.",
                postId,
                payload.Platform,
                exception.GetType().Name);

            return await FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.OutcomeUnknown,
                $"platform {payload.Platform} threw an uncategorised {exception.GetType().Name} during publishing",
                clearAttemptMarker: false,
                cancellationToken);
        }

        var publishedAt = DateTime.UtcNow;
        if (!await store.TryMarkPublishedAsync(
                postId,
                claimedAt,
                publishedAt,
                published.ExternalPostId,
                cancellationToken))
        {
            // The platform accepted the content, but this worker no longer owns
            // the post, so it must not write the result. The write-ahead
            // marker written before the publish request is still set, which
            // keeps the post out of FindDueAsync and prevents another worker
            // from double-posting. The user resolves it by rescheduling or
            // cancelling the post, which clears the marker.
            logger.LogWarning(
                "Content post {ContentPostId} was published to {Platform} as external post " +
                "{ExternalPostId}, but its publish claim was lost before the status could be " +
                "recorded. The post's publish-attempt marker stays set, so it will not be " +
                "retried automatically.",
                postId,
                payload.Platform,
                published.ExternalPostId);

            return new PublishAttemptResult(
                postId,
                PublishOutcome.Failed,
                PublishFailureReason.PublishClaimLost,
                published.ExternalPostId);
        }

        logger.LogInformation(
            "Published content post {ContentPostId} for workspace {WorkspaceId} to {Platform} " +
            "as external post {ExternalPostId} via social account {SocialAccountId}.",
            postId,
            payload.WorkspaceId,
            payload.Platform,
            published.ExternalPostId,
            account.SocialAccountId);

        return new PublishAttemptResult(
            postId,
            PublishOutcome.Published,
            null,
            published.ExternalPostId);
    }

    private Task<PublishAttemptResult> FailForAccountAsync(
        ScheduledPostCandidate candidate,
        DateTime claimedAt,
        ConnectedAccountSelection selection,
        int accountCount,
        ScheduledPostPayload payload,
        CancellationToken cancellationToken) =>
        selection switch
        {
            ConnectedAccountSelection.Ambiguous => FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.SocialAccountAmbiguous,
                $"workspace {payload.WorkspaceId} has several connected {payload.Platform} accounts",
                clearAttemptMarker: false,
                cancellationToken),

            ConnectedAccountSelection.Expired => FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.CredentialsExpired,
                $"the {payload.Platform} account for workspace {payload.WorkspaceId} has expired credentials",
                clearAttemptMarker: false,
                cancellationToken),

            ConnectedAccountSelection.NotConnected => FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.SocialAccountNotConnected,
                $"workspace {payload.WorkspaceId} has no connected {payload.Platform} account",
                clearAttemptMarker: false,
                cancellationToken),

            _ => FailAsync(
                candidate,
                claimedAt,
                PublishFailureReason.SocialAccountNotFound,
                accountCount == 0
                    ? $"workspace {payload.WorkspaceId} has no {payload.Platform} account"
                    : $"workspace {payload.WorkspaceId} has no usable {payload.Platform} account",
                clearAttemptMarker: false,
                cancellationToken)
        };

    private async Task<PublishAttemptResult> FailAsync(
        ScheduledPostCandidate candidate,
        DateTime claimedAt,
        PublishFailureReason reason,
        string detail,
        bool clearAttemptMarker,
        CancellationToken cancellationToken)
    {
        var recorded = await store.TryRecordPublishFailureAsync(
            candidate.ContentPostId,
            claimedAt,
            reason,
            DateTime.UtcNow,
            clearAttemptMarker,
            cancellationToken);

        logger.LogWarning(
            "Publishing content post {ContentPostId} for workspace {WorkspaceId} on " +
            "{Platform} failed with {FailureReason}: {Detail}. The post stays Scheduled " +
            "with the reason set, so it is held out of the retry queue until the user " +
            "reschedules or cancels it. Failure recorded: {FailureRecorded}.",
            candidate.ContentPostId,
            candidate.WorkspaceId,
            candidate.Platform,
            reason,
            detail,
            recorded);

        return recorded
            ? new PublishAttemptResult(candidate.ContentPostId, PublishOutcome.Failed, reason, null)
            : new PublishAttemptResult(
                candidate.ContentPostId,
                PublishOutcome.Failed,
                PublishFailureReason.PublishClaimLost,
                null);
    }

    private static PublishAttemptResult Skipped(
        Guid contentPostId,
        PublishFailureReason reason) =>
        new(contentPostId, PublishOutcome.Skipped, reason, null);
}
