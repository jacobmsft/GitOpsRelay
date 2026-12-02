using System.Collections.ObjectModel;
using System.Text.Json;

namespace GitOpsRelay.Core.Queues;

/// <summary>
/// Base for queue providers' leases. It enforces the rules every provider shares: a lease is settled
/// (completed, abandoned or dead-lettered) at most once; a settled lease can't be renewed; disposing an
/// unsettled lease releases the message for redelivery; and operations on one lease run one at a time.
/// Providers implement only the broker calls.
/// </summary>
public abstract class SignalMessageLease : ISignalMessageLease
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _settled;

    public abstract string MessageId { get; }
    public virtual string? SessionId => null;
    public virtual string ContentType => SignalQueueMessage.CloudEventsContentType;
    public abstract DateTimeOffset EnqueuedAt { get; }
    public DateTimeOffset? LockedUntil { get; protected set; }
    public virtual IReadOnlyDictionary<string, JsonElement> Properties => ReadOnlyDictionary<string, JsonElement>.Empty;
    public abstract ReadOnlyMemory<byte> RawPayload { get; }
    public abstract int DeliveryCount { get; }

    public ValueTask CompleteAsync(CancellationToken cancellationToken) =>
        SettleAsync(() => CompleteCoreAsync(cancellationToken), cancellationToken);

    public ValueTask AbandonAsync(TimeSpan? retryDelay, CancellationToken cancellationToken) =>
        SettleAsync(() => AbandonCoreAsync(retryDelay ?? TimeSpan.Zero, cancellationToken), cancellationToken);

    public ValueTask DeadLetterAsync(string reason, string? description, CancellationToken cancellationToken) =>
        SettleAsync(() => DeadLetterCoreAsync(reason, description, cancellationToken), cancellationToken);

    public async ValueTask<DateTimeOffset?> RenewLockAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            LockedUntil = await RenewCoreAsync(cancellationToken).ConfigureAwait(false);
            return LockedUntil;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_settled) return;
            _settled = true;
            try { await AbandonCoreAsync(TimeSpan.Zero, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) when (IsLeaseLost(ex))
            {
                // The lease already expired and the message will be delivered again; nothing to release.
            }
        }
        finally { _gate.Release(); }
        GC.SuppressFinalize(this);
    }

    protected abstract Task CompleteCoreAsync(CancellationToken cancellationToken);

    protected abstract Task AbandonCoreAsync(TimeSpan retryDelay, CancellationToken cancellationToken);

    protected virtual Task DeadLetterCoreAsync(string reason, string? description, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This queue has no dead-letter operation.");

    /// <summary>Extends the lease and returns its new expiry.</summary>
    protected abstract Task<DateTimeOffset?> RenewCoreAsync(CancellationToken cancellationToken);

    /// <summary>True when <paramref name="exception"/> means the lease expired and another consumer has the message.</summary>
    protected abstract bool IsLeaseLost(Exception exception);

    private async ValueTask SettleAsync(Func<Task> settle, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureActive();
            await settle().ConfigureAwait(false);
            _settled = true;
        }
        finally { _gate.Release(); }
    }

    private void EnsureActive()
    {
        if (_settled) throw new InvalidOperationException("The queue message lease has already been settled.");
    }
}
