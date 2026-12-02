using Azure.Storage.Queues;
using GitOpsRelay.Queues.AzureStorage;

namespace GitOpsRelay.IntegrationTests;

public sealed class AzureStorageQueueConsumerTests
{
    [AzuriteFact]
    public async Task DeliversUntilCompleted()
    {
        var name = "relay-test-" + Guid.NewGuid().ToString("N");
        var queue = new QueueClient("UseDevelopmentStorage=true", name);
        await queue.CreateAsync();
        try
        {
            await QueueContract.DeliversUntilCompletedAsync(new AzureStorageQueuePublisher(queue),
                new AzureStorageQueueConsumer(new QueueClient("UseDevelopmentStorage=true", name), TimeSpan.FromSeconds(1)));
            Assert.Equal(0, (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);
        }
        finally { await queue.DeleteAsync(); }
    }
}
