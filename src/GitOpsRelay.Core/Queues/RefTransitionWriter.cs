using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Core.Queues;

public sealed class RefTransitionWriter(IRefSnapshotStore store, ISignalDeduplicator deduplicator,
    ISignalQueuePublisher publisher, TimeSpan reservationTtl, TimeSpan dedupWindow)
{
    /// <summary>
    /// Publishes a signal unless a send with the same transition key and scope was already
    /// recorded within the retention window. Ref transitions scope by the prior snapshot
    /// version so a legitimate rollback and roll-forward is not suppressed.
    /// </summary>
    public async ValueTask PublishOnceAsync(GitSignal signal, string? scope, CancellationToken cancellationToken)
    {
        var key = IdempotencyKey.Create(signal.Idempotencykey, scope);
        var result = await deduplicator.TryReserveAsync(key, reservationTtl, dedupWindow, cancellationToken);
        if (result.Status == SignalDeduplicationStatus.DuplicateCommitted) return;
        if (result.Status != SignalDeduplicationStatus.Reserved || result.Reservation is null)
            throw new InvalidOperationException("Signal reservation unavailable; retry required.");
        await using var reservation = result.Reservation;
        var published = await publisher.PublishAsync(new SignalQueueMessage { Signal = signal }, cancellationToken);
        if (!published.Published) throw new IOException("Queue did not accept the Git signal.");
        await reservation.CommitAsync(cancellationToken);
    }

    public async ValueTask WriteAsync(CanonicalRepositoryId id, string refName, string? beforeVersion,
        string? after, IEnumerable<GitSignal> signals, CancellationToken cancellationToken)
    {
        foreach (var signal in signals)
            await PublishOnceAsync(signal, beforeVersion, cancellationToken);
        var saved = await store.TryCompareAndSwapRefAsync(id, refName, beforeVersion, after, cancellationToken);
        if (!saved.Saved) throw new InvalidOperationException("Ref changed during publication; retry required.");
    }
}
