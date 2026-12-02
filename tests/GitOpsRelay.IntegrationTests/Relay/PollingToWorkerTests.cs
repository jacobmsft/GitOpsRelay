using System.Text.Json;
using Azure.Data.Tables;
using Azure.Storage.Queues;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Queues.AzureStorage;
using GitOpsRelay.Storage.AzureTables;

namespace GitOpsRelay.IntegrationTests;

/// <summary>The whole polling path with separate processes: real Git → relay (--poll-once) → Azurite → echo worker.</summary>
public sealed class PollingToWorkerTests
{
    [AzuriteFact]
    public async Task RealGitToOfflineWorkerAndRestartAfterCommittedSend()
    {
        var id = Guid.NewGuid().ToString("N");
        using var repo = await TestGitRepository.CreateAsync();
        var queue = new QueueClient("UseDevelopmentStorage=true", "relay-" + id);
        var table = new TableClient("UseDevelopmentStorage=true", "Relay" + id);
        var identity = TestData.Repository();
        var repoId = CanonicalRepositoryId.FromRemote(identity.CloneUrl);
        var store = new AzureTableRefSnapshotStore(table);
        const string main = "refs/heads/main";
        async Task Poll()
        {
            var result = await TestProcess.RunRelayOnceAsync(new()
            {
                ["GITOPSRELAY_REPOSITORIES__0__URL"] = identity.CloneUrl, ["GITOPSRELAY_REPOSITORIES__0__REMOTE"] = repo.Location,
                ["GITOPSRELAY_TABLE_NAME"] = table.Name, ["GITOPSRELAY_QUEUE_NAME"] = queue.Name
            });
            Assert.True(result.Code == 0, result.Error);
        }
        async Task AssertDelivery(string before, string after)
        {
            var result = await TestProcess.RunEchoWorkerOnceAsync(queue.Name);
            Assert.True(result.Code == 0, result.Error);
            var signal = JsonSerializer.Deserialize(result.Output, GitSignalJsonContext.Default.GitSignal)!;
            Assert.Equal(repoId.Value, signal.Data.Repository.CanonicalId);
            Assert.Equal(main, signal.Subject);
            Assert.Equal(before, signal.Data.Change!.BeforeSha);
            Assert.Equal(after, signal.Data.Change.AfterSha);
            Assert.Equal(0, (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);
        }

        try
        {
            var a = await repo.CommitAsync("A");
            await Poll();
            Assert.Empty((await queue.PeekMessagesAsync()).Value);
            var b = await repo.CommitAsync("B");
            await Poll();
            await Poll();
            await AssertDelivery(a, b);

            // Reproduce durable state at the crash boundary: C accepted and recorded, snapshot still B.
            var c = await repo.CommitAsync("C");
            var snapshot = await store.ReadRefAsync(repoId, main);
            Assert.Equal(b, snapshot!.ObjectId);
            var change = Assert.Single(new GitSignalNormalizer().CreateRefTransitionSignals(identity, TestData.Ingestion(), main, "branch", b, c));
            var key = IdempotencyKey.Create(change.Idempotencykey, snapshot.Version);
            var reserved = await new AzureTableSignalDeduplicator(table, TimeProvider.System)
                .TryReserveAsync(key, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), default);
            await using var reservation = reserved.Reservation!;
            var receipt = await new AzureStorageQueuePublisher(queue).PublishAsync(new SignalQueueMessage { Signal = change }, default);
            Assert.True(receipt.Published, receipt.Error);
            await reservation.CommitAsync(default);
            await Poll();
            Assert.Equal(c, (await store.ReadRefAsync(repoId, main))!.ObjectId);
            await AssertDelivery(b, c);
        }
        finally
        {
            await queue.DeleteIfExistsAsync();
            try { await table.DeleteAsync(); }
            catch (Azure.RequestFailedException ex) when (ex.Status == 404) { }
        }
    }
}
