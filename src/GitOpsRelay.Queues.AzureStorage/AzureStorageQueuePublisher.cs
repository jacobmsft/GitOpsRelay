using Azure;
using Azure.Storage.Queues;
using GitOpsRelay.Core.Queues;

namespace GitOpsRelay.Queues.AzureStorage;

public sealed class AzureStorageQueuePublisher(QueueClient queue) : ISignalQueuePublisher
{
    private const int MaxMessageBytes = 64 * 1024;

    public SignalQueueCapabilities Capabilities => SignalQueueCapabilities.None;

    public async ValueTask<SignalPublishResult> PublishAsync(SignalQueueMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (message.RejectIfRoutedElsewhere(queue.Name) is { } misrouted) return misrouted;
        var body = message.ToJsonBytes();
        if (body.Length > MaxMessageBytes)
            return new(false, Error: "CloudEvent exceeds the Storage Queue 64 KiB limit.");
        try
        {
            var receipt = await queue.SendMessageAsync(new BinaryData(body), cancellationToken: cancellationToken);
            return new(true, receipt.Value.MessageId);
        }
        catch (RequestFailedException ex)
        {
            return new(false, Error: $"Storage Queue send failed ({ex.Status}, {ex.ErrorCode}).");
        }
    }

    public ValueTask<IReadOnlyList<SignalPublishResult>> PublishBatchAsync(
        IReadOnlyCollection<SignalQueueMessage> messages, CancellationToken cancellationToken) =>
        this.PublishEachAsync(messages, cancellationToken);
}
