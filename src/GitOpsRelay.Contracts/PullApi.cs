using System.Text.Json;

namespace GitOpsRelay.Contracts;

/// <summary>
/// A message leased through the relay's pull API (<c>POST /v1/subscriptions/{name}/lease</c>).
/// <see cref="Signal"/> is the unmodified CloudEvents JSON. Settle the lease by posting the
/// <see cref="Receipt"/> to <c>/v1/subscriptions/{name}/messages/{messageId}/{complete|abandon|renew|deadletter}</c>.
/// </summary>
public sealed record PulledSignal(
    string MessageId,
    string Receipt,
    int DeliveryCount,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset? LockedUntil,
    JsonElement Signal);

/// <summary>Body of a pull API settle request.</summary>
public sealed record PullSettleRequest(
    string Receipt,
    double? RetryDelaySeconds = null,
    string? Reason = null,
    string? Description = null);

/// <summary>Response to a pull API renew request.</summary>
public sealed record PullRenewResponse(DateTimeOffset LockedUntil);

/// <summary>Limits on <c>POST /v1/subscriptions/{name}/lease</c> that the relay and its clients share.</summary>
public static class PullApiLimits
{
    /// <summary>The longest a lease request may wait for a message.</summary>
    public const int MaxWaitSeconds = 30;
}
