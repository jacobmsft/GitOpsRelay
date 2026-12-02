using GitOpsRelay.Core.Queues;

namespace GitOpsRelay.Queues.Sqlite;

/// <summary>A message leased from a <see cref="SqliteSignalQueue"/>, identified by its ID and receipt.</summary>
public sealed class SqliteMessageLease : SignalMessageLease
{
    private readonly SqliteSignalQueue _queue;
    private readonly byte[] _body;

    internal SqliteMessageLease(SqliteSignalQueue queue, string messageId, string receipt, byte[] body,
        DateTimeOffset enqueuedAt, int deliveryCount, DateTimeOffset lockedUntil)
    {
        _queue = queue;
        _body = body;
        MessageId = messageId;
        Receipt = receipt;
        EnqueuedAt = enqueuedAt;
        DeliveryCount = deliveryCount;
        LockedUntil = lockedUntil;
    }

    public override string MessageId { get; }
    public string Receipt { get; }
    public override DateTimeOffset EnqueuedAt { get; }
    public override ReadOnlyMemory<byte> RawPayload => _body;
    public override int DeliveryCount { get; }

    protected override Task CompleteCoreAsync(CancellationToken cancellationToken) =>
        _queue.CompleteAsync(MessageId, Receipt, cancellationToken);

    protected override Task AbandonCoreAsync(TimeSpan retryDelay, CancellationToken cancellationToken) =>
        _queue.AbandonAsync(MessageId, Receipt, retryDelay, cancellationToken);

    protected override Task DeadLetterCoreAsync(string reason, string? description, CancellationToken cancellationToken) =>
        _queue.DeadLetterAsync(MessageId, Receipt, reason, description, cancellationToken);

    protected override async Task<DateTimeOffset?> RenewCoreAsync(CancellationToken cancellationToken) =>
        await _queue.RenewAsync(MessageId, Receipt, cancellationToken);

    protected override bool IsLeaseLost(Exception exception) => exception is InvalidOperationException;
}
