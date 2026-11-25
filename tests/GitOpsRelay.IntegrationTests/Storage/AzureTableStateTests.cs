using Azure.Data.Tables;
using GitOpsRelay.Storage.AzureTables;

namespace GitOpsRelay.IntegrationTests;

public sealed class AzureTableStateTests
{
    [AzuriteFact]
    public Task SnapshotStoreKeepsStateAcrossRestarts() =>
        WithTableAsync(name => StateStoreContract.SnapshotStoreAsync(() => new AzureTableRefSnapshotStore(Client(name))));

    [AzuriteFact]
    public Task DeduplicatorDistinguishesInFlightFromCommittedAndFencesExpiredOwners() =>
        WithTableAsync(name => StateStoreContract.DeduplicatorAsync(clock => new AzureTableSignalDeduplicator(Client(name), clock)));

    private static TableClient Client(string name) => new("UseDevelopmentStorage=true", name);

    private static async Task WithTableAsync(Func<string, Task> test)
    {
        var name = "RelayTest" + Guid.NewGuid().ToString("N");
        await Client(name).CreateAsync();
        try { await test(name); }
        finally { await Client(name).DeleteAsync(); }
    }
}
