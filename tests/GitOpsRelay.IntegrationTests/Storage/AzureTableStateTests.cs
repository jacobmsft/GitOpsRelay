using Azure.Data.Tables;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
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

    [AzuriteFact]
    public Task EveryRowSaysWhatKindItIs() => WithTableAsync(async name =>
    {
        var table = Client(name);
        var repo = CanonicalRepositoryId.FromRemote("https://example.org/team/project.git");
        var store = new AzureTableRefSnapshotStore(table);
        RefSnapshotSeed[] seeds = [new("refs/heads/main", TestData.Sha1)];
        Assert.True(await store.TrySeedBaselineAsync(repo, seeds.ToAsyncEnumerable()));
        var reserved = await new AzureTableSignalDeduplicator(table, TimeProvider.System)
            .TryReserveAsync("transition", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), default);
        await reserved.Reservation!.CommitAsync(default);
        await using var lease = await new AzureTablePollLeaseProvider(table, TimeProvider.System)
            .TryAcquireAsync(repo.Value, TimeSpan.FromMinutes(1), default);

        var rows = await table.QueryAsync<TableEntity>().ToListAsync();
        Assert.Equal(["baseline", "dedup", "lock", "ref"], rows.Select(row => row.GetString("Kind")).Order());
        Assert.All(rows.Where(row => row.GetString("Kind") != "dedup"), row => Assert.Equal(repo.Value, row.GetString("Repository")));
    });

    private static TableClient Client(string name) => new("UseDevelopmentStorage=true", name);

    private static async Task WithTableAsync(Func<string, Task> test)
    {
        var name = "RelayTest" + Guid.NewGuid().ToString("N");
        await Client(name).CreateAsync();
        try { await test(name); }
        finally { await Client(name).DeleteAsync(); }
    }
}
