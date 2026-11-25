using Azure;
using Azure.Storage.Queues;
using Azure.Storage.Queues.Models;
using GitOpsRelay.Core.Queues;

namespace GitOpsRelay.Queues.AzureStorage;

public sealed class AzureStorageQueueConsumer : ISignalQueueConsumer
{
    private readonly QueueClient _queue;
    private readonly TimeSpan _visibility;

    public AzureStorageQueueConsumer(QueueClient queue, TimeSpan? visibilityTimeout = null)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _visibility = visibilityTimeout ?? TimeSpan.FromSeconds(30);
        ValidateVisibility(_visibility, allowZero: false);
    }

    public SignalQueueCapabilities Capabilities =>
        SignalQueueCapabilities.DelayedRetry | SignalQueueCapabilities.LeaseRenewal;

    public ValueTask<IReadOnlyList<ISignalMessageLease>> ReceiveAsync(int maximumMessages,
        TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
        SignalQueueProviders.ReceiveWithWaitAsync<ISignalMessageLease>(maximumMessages, maxWaitTime, async token =>
        {
            var response = await _queue.ReceiveMessagesAsync(maximumMessages, _visibility, token);
            return Array.ConvertAll<QueueMessage, ISignalMessageLease>(response.Value, item => new Lease(_queue, item, _visibility));
        }, cancellationToken);

    private static void ValidateVisibility(TimeSpan duration, bool allowZero)
    {
        if (duration < (allowZero ? TimeSpan.Zero : TimeSpan.FromSeconds(1))
            || duration > TimeSpan.FromDays(7) || duration.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new ArgumentOutOfRangeException(nameof(duration), "Use whole seconds up to seven days.");
    }

    // Storage Queues issue a new pop receipt on every update, so renewing replaces the one used to settle.
    private sealed class Lease : SignalMessageLease
    {
        private readonly QueueClient _queue;
        private readonly QueueMessage _message;
        private readonly TimeSpan _visibility;
        private string _receipt;

        public Lease(QueueClient queue, QueueMessage message, TimeSpan visibility)
        {
            _queue = queue;
            _message = message;
            _visibility = visibility;
            _receipt = message.PopReceipt;
            LockedUntil = message.NextVisibleOn;
        }

        public override string MessageId => _message.MessageId;
        public override DateTimeOffset EnqueuedAt => _message.InsertedOn ?? throw new InvalidDataException("Missing queue insertion time.");
        public override ReadOnlyMemory<byte> RawPayload => _message.Body.ToMemory();
        public override int DeliveryCount => checked((int)_message.DequeueCount);

        protected override Task CompleteCoreAsync(CancellationToken cancellationToken) =>
            _queue.DeleteMessageAsync(MessageId, _receipt, cancellationToken);

        protected override Task AbandonCoreAsync(TimeSpan retryDelay, CancellationToken cancellationToken)
        {
            ValidateVisibility(retryDelay, allowZero: true);
            return _queue.UpdateMessageAsync(MessageId, _receipt, _message.Body, retryDelay, cancellationToken);
        }

        protected override async Task<DateTimeOffset?> RenewCoreAsync(CancellationToken cancellationToken)
        {
            var response = await _queue.UpdateMessageAsync(MessageId, _receipt, _message.Body, _visibility, cancellationToken);
            _receipt = response.Value.PopReceipt;
            return response.Value.NextVisibleOn;
        }

        protected override bool IsLeaseLost(Exception exception) =>
            exception is RequestFailedException { ErrorCode: "PopReceiptMismatch" or "MessageNotFound" };
    }
}
