using System.Text.Json;
using Azure.Storage.Queues;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Queues.AzureStorage;

namespace GitOpsRelay.IntegrationTests;

public sealed class AzureStorageQueuePublisherTests
{
    [AzuriteFact]
    public async Task OfflineConsumerCanLaterReceiveTheExactPublishedTransition()
    {
        var queueName = "relay-test-" + Guid.NewGuid().ToString("N");
        QueueClient Client() => new("UseDevelopmentStorage=true", queueName);
        var queue = Client();
        var message = new SignalQueueMessage { Signal = TestSignals.MainPush() };
        var publisher = new AzureStorageQueuePublisher(queue);
        var unavailable = await publisher.PublishAsync(message, default);
        Assert.False(unavailable.Published);
        Assert.NotNull(unavailable.Error);
        await queue.CreateAsync();
        try
        {
            var results = await publisher.PublishBatchAsync([message with { RoutingTarget = "other" }, message], default);
            Assert.False(results[0].Published);
            Assert.True(results[1].Published, results[1].Error);

            var worker = Client();
            var received = (await worker.ReceiveMessageAsync()).Value;
            Assert.Equal(results[1].MessageId, received.MessageId);
            var signal = JsonSerializer.Deserialize(received.Body, GitSignalJsonContext.Default.GitSignal)!;
            Assert.Equal(message.Signal.Id, signal.Id);
            Assert.Equal(message.Signal.Idempotencykey, signal.Idempotencykey);
            Assert.Equal(GitSignalTypes.Push, signal.Type);
            Assert.Equal("refs/heads/main", signal.Subject);
            Assert.Equal(TestData.Sha1, signal.Data.Change!.BeforeSha);
            Assert.Equal(TestData.Sha1Next, signal.Data.Change.AfterSha);
            await worker.DeleteMessageAsync(received.MessageId, received.PopReceipt);
            Assert.Empty((await worker.PeekMessagesAsync()).Value);
        }
        finally
        {
            await queue.DeleteAsync();
        }
    }
}
