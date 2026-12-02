using Azure.Data.Tables;
using GitOpsRelay.Storage.AzureTables;

namespace GitOpsRelay.IntegrationTests;

public sealed class AzureTablePollLeaseTests
{
    private const string Repo = "example.org/team/app";

    [AzuriteFact]
    public async Task OnlyOneInstanceHoldsARepoLeaseUntilReleaseOrExpiry()
    {
        var name = "Lease" + Guid.NewGuid().ToString("N");
        var table = new TableClient("UseDevelopmentStorage=true", name);
        await table.CreateAsync();
        try
        {
            var clock = new TestClock();
            var duration = TimeSpan.FromMinutes(1);
            ValueTask<GitOpsRelay.Core.State.IDistributedPollLease?> Acquire(string repo) =>
                new AzureTablePollLeaseProvider(new TableClient("UseDevelopmentStorage=true", name), clock)
                    .TryAcquireAsync(repo, duration, default);

            var first = await Acquire(Repo);
            Assert.NotNull(first);
            Assert.Null(await Acquire(Repo));
            await using (var otherRepo = await Acquire("example.org/team/other"))
                Assert.NotNull(otherRepo);
            await first.DisposeAsync();

            // A holder that stops renewing (e.g. crashed) loses the lease once it expires.
            var stale = await Acquire(Repo);
            Assert.NotNull(stale);
            clock.Now += duration * 2;
            await using var takeover = await Acquire(Repo);
            Assert.NotNull(takeover);
            Assert.False(await stale.RenewAsync(duration, default));
            Assert.True(stale.LeaseLostToken.IsCancellationRequested);
            await stale.DisposeAsync();
            Assert.Null(await Acquire(Repo));
        }
        finally { await table.DeleteAsync(); }
    }

    [AzuriteFact]
    public async Task HeldLeaseRenewsItselfInTheBackground()
    {
        var name = "Lease" + Guid.NewGuid().ToString("N");
        var table = new TableClient("UseDevelopmentStorage=true", name);
        await table.CreateAsync();
        try
        {
            var duration = TimeSpan.FromSeconds(3);
            await using var held = await new AzureTablePollLeaseProvider(table, TimeProvider.System)
                .TryAcquireAsync(Repo, duration, default);
            Assert.NotNull(held);
            await Task.Delay(duration + TimeSpan.FromSeconds(1));
            Assert.False(held.LeaseLostToken.IsCancellationRequested);
            Assert.Null(await new AzureTablePollLeaseProvider(new TableClient("UseDevelopmentStorage=true", name),
                TimeProvider.System).TryAcquireAsync(Repo, duration, default));
        }
        finally { await table.DeleteAsync(); }
    }
}
