using System.Text.Json;
using Azure.Storage.Queues;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Queues.AzureStorage;

namespace GitOpsRelay.IntegrationTests;

public sealed class EchoWorkerTests
{
    [AzuriteFact]
    public async Task SeparateWorkerProcessPrintsAndAcknowledgesOnlyValidSignals()
    {
        var queue = new QueueClient("UseDevelopmentStorage=true", "echo-test-" + Guid.NewGuid().ToString("N"));
        await queue.CreateAsync();
        try
        {
            var signal = TestSignals.MainPush();
            Assert.True((await new AzureStorageQueuePublisher(queue).PublishAsync(new SignalQueueMessage { Signal = signal }, default)).Published);
            var (code, output, error) = await TestProcess.RunEchoWorkerOnceAsync(queue.Name);
            Assert.True(code == 0, error);
            var printed = JsonSerializer.Deserialize(output, GitSignalJsonContext.Default.GitSignal)!;
            Assert.Equal(signal.Id, printed.Id);
            Assert.Equal(signal.Data.Repository.CanonicalId, printed.Data.Repository.CanonicalId);
            Assert.Equal(signal.Data.Change, printed.Data.Change);
            Assert.Equal(0, (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);

            await queue.SendMessageAsync("not-json");
            var invalid = await TestProcess.RunEchoWorkerOnceAsync(queue.Name);
            Assert.Equal(1, invalid.Code);
            Assert.Empty(invalid.Output);
            Assert.Equal("not-json", (await queue.ReceiveMessageAsync()).Value.Body.ToString());
        }
        finally { await queue.DeleteAsync(); }
    }
}
