using Api.Application.SocialAccounts;
using Api.Domain.Enums;

namespace Api.Application.Scheduling;

public interface IScheduledPostStore
{
    Task<IReadOnlyList<ScheduledPostCandidate>> FindDueAsync(
        DateTime now,
        int limit,
        CancellationToken cancellationToken);

    Task<bool> TryClaimAsync(
        Guid contentPostId,
        DateTime now,
        TimeSpan claimExpiry,
        CancellationToken cancellationToken);

    Task<bool> TryClaimForImmediatePublishAsync(
        Guid contentPostId,
        Guid workspaceId,
        DateTime now,
        TimeSpan claimExpiry,
        CancellationToken cancellationToken);

    Task<bool> TryCancelScheduleAsync(
        Guid contentPostId,
        Guid workspaceId,
        DateTime now,
        TimeSpan claimExpiry,
        CancellationToken cancellationToken);

    /// <summary>
    /// Atomically schedules an approved post, or reschedules a post that is
    /// already scheduled. Succeeds only while the post is approved or scheduled
    /// and holds no un-expired publish claim, so a reschedule can never land
    /// under an in-flight publish and release the claim that finalises it.
    /// Returns false when the post is not writable at this instant.
    /// </summary>
    Task<bool> TryScheduleAsync(
        Guid contentPostId,
        Guid workspaceId,
        DateTime scheduledAt,
        DateTime now,
        TimeSpan claimExpiry,
        CancellationToken cancellationToken);

    /// <summary>
    /// Loads the publishable text for a claimed post, or null when the post no
    /// longer exists.
    /// </summary>
    Task<ScheduledPostPayload?> GetPublishPayloadAsync(
        Guid contentPostId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Connected social accounts for a workspace and platform, newest first.
    /// Scoping the query to the workspace is what enforces publish ownership.
    /// </summary>
    Task<IReadOnlyList<PublishAccountCandidate>> FindPublishAccountsAsync(
        Guid workspaceId,
        ContentPlatform platform,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets the publish-attempt write-ahead marker atomically, so a subsequent
    /// crash cannot cause a second attempt at the same platform call. Must be
    /// called immediately before the platform publish request. Returns false
    /// when the row no longer satisfies Status == Scheduled, holds a different
    /// claim, or already has the marker set — in each case the caller must
    /// skip the platform call.
    /// </summary>
    Task<bool> TryBeginPublishAttemptAsync(
        Guid contentPostId,
        DateTime claimedAt,
        DateTime attemptStartedAt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Marks a claimed post published, keeping the platform's own post id so
    /// metrics can be fetched for it later. Also clears the attempt marker, so
    /// a successful publish leaves no trace that could block a future
    /// reschedule. Returns false when the claim or the status no longer
    /// matches, meaning this worker no longer owns the post.
    /// </summary>
    Task<bool> TryMarkPublishedAsync(
        Guid contentPostId,
        DateTime claimedAt,
        DateTime publishedAt,
        string? externalPostId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records why a publish attempt failed. Setting the reason parks the
    /// post: the store's <c>FindDueAsync</c> and <c>TryClaimAsync</c> exclude
    /// rows whose reason is non-null, so the post is not retried
    /// automatically. The user clears the reason by rescheduling, cancelling
    /// or invoking publish-now. When <paramref name="clearAttemptMarker"/> is
    /// true the write-ahead marker is also cleared, which only happens for
    /// failures proving the platform did not accept the post; otherwise the
    /// marker is left set so the UI can tell the user the post may already
    /// have been published. Returns false when the claim or status no longer
    /// matches.
    /// </summary>
    Task<bool> TryRecordPublishFailureAsync(
        Guid contentPostId,
        DateTime claimedAt,
        PublishFailureReason reason,
        DateTime failedAt,
        bool clearAttemptMarker,
        CancellationToken cancellationToken);
}

public interface IScheduledPostProcessor
{
    Task<ScheduledPostRunResult> RunOnceAsync(CancellationToken cancellationToken);
}

public sealed record ScheduledPostRunResult(
    int DueFound,
    int Claimed,
    int SkippedAlreadyClaimed,
    int Published = 0,
    int Failed = 0);

/// <summary>The parts of a post that become the published text.</summary>
public sealed record ScheduledPostPayload(
    Guid ContentPostId,
    Guid WorkspaceId,
    ContentPlatform Platform,
    ContentPostStatus Status,
    string Content,
    string CallToAction,
    IReadOnlyList<string> Hashtags);

/// <summary>
/// A social account a post could be published through. Carries only what the
/// publisher needs; the access token is still encrypted at rest.
/// </summary>
public sealed record PublishAccountCandidate(
    Guid SocialAccountId,
    Guid WorkspaceId,
    ContentPlatform Platform,
    string PlatformAccountId,
    SocialAccountStatus Status,
    string? AccessTokenEncrypted,
    DateTime? TokenExpiresAt) : ISocialAccountCandidate;
