using Azure.Data.Tables;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.State;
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
    public Task CleanupRemovesOnlyWhatNothingNeeds() => WithTableAsync(name => StateStoreContract.CleanupAsync(clock =>
        (new AzureTableRefSnapshotStore(Client(name)), new AzureTableSignalDeduplicator(Client(name), clock),
            new AzureTableStateCleanup(Client(name), clock), new AzureTableRepositoryActivity(Client(name)))));

    [AzuriteFact]
    public Task ActivityListsSeededAndRecentlyChangedRepositories() => WithTableAsync(name =>
        StateStoreContract.RepositoryActivityAsync(new AzureTableRefSnapshotStore(Client(name)),
            new AzureTableRepositoryActivity(Client(name))));

    [AzuriteFact]
    public Task CleanupRemovesExpiredPollLocks() => WithTableAsync(async name =>
    {
        var clock = new TestClock();
        var lease = await new AzureTablePollLeaseProvider(Client(name), clock)
            .TryAcquireAsync("example.org/team/project", TimeSpan.FromMinutes(1), default);
        var cleanup = new AzureTableStateCleanup(Client(name), clock);
        Assert.Equal(StateCleanupResult.None, await cleanup.CleanUpAsync(new(clock.Now, clock.Now, null), default));
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(new StateCleanupResult(1, 0, 0), await cleanup.CleanUpAsync(new(clock.Now, clock.Now, null), default));
        await lease!.DisposeAsync();
    });

    [AzuriteFact]
    public Task CleanupSkipsRepositoriesBeingPolledAndRemovesLargeOnes() => WithTableAsync(async name =>
    {
        var table = Client(name);
        var clock = new TestClock();
        var repo = CanonicalRepositoryId.FromRemote("https://example.org/team/large.git");
        var store = new AzureTableRefSnapshotStore(table);
        // More rows than one table transaction can delete.
        var seeds = Enumerable.Range(0, 150).Select(i => new RefSnapshotSeed($"refs/tags/v{i}", TestData.Sha1));
        Assert.True(await store.TrySeedBaselineAsync(repo, seeds.ToAsyncEnumerable()));
        var cleanup = new AzureTableStateCleanup(table, clock);
        var policy = new StateCleanupPolicy(clock.Now, clock.Now, clock.Now + TimeSpan.FromDays(1));

        await using (var poll = await new AzureTablePollLeaseProvider(table, clock)
            .TryAcquireAsync(repo.Value, TimeSpan.FromMinutes(1), default))
        {
            Assert.NotNull(poll);
            Assert.Equal(StateCleanupResult.None, await cleanup.CleanUpAsync(policy, default));
            Assert.True(await store.IsBaselineSeededAsync(repo));
        }

        Assert.Equal(new StateCleanupResult(0, 0, 1), await cleanup.CleanUpAsync(policy, default));
        Assert.Empty(await table.QueryAsync<TableEntity>().ToListAsync());
    });

    [AzuriteFact]
    public Task CleanupFinishesAnInterruptedRemoval() => WithTableAsync(async name =>
    {
        var table = Client(name);
        var clock = new TestClock();
        var repo = CanonicalRepositoryId.FromRemote("https://example.org/team/project.git");
        var store = new AzureTableRefSnapshotStore(table);
        RefSnapshotSeed[] seeds = [new("refs/heads/main", TestData.Sha1)];
        Assert.True(await store.TrySeedBaselineAsync(repo, seeds.ToAsyncEnumerable()));
        // A removal that stopped right after deleting the baseline.
        var baseline = (await table.QueryAsync<TableEntity>("Kind eq 'baseline'").ToListAsync()).Single();
        await table.DeleteEntityAsync(baseline.PartitionKey, baseline.RowKey);
        var cleanup = new AzureTableStateCleanup(table, clock);

        // Rows newer than the cutoff may be a first poll still writing its refs, so they stay.
        Assert.Equal(StateCleanupResult.None,
            await cleanup.CleanUpAsync(new(clock.Now, clock.Now, clock.Now - TimeSpan.FromDays(7)), default));
        Assert.NotNull(await store.ReadRefAsync(repo, "refs/heads/main"));

        await cleanup.CleanUpAsync(new(clock.Now, clock.Now, clock.Now + TimeSpan.FromDays(1)), default);
        Assert.Empty(await table.QueryAsync<TableEntity>().ToListAsync());
    });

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
