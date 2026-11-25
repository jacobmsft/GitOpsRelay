using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.IntegrationTests;

/// <summary>
/// Behavior every durable state provider must have. Each factory call returns a new instance over
/// the same storage, which is how these checks simulate a relay restart.
/// </summary>
internal static class StateStoreContract
{
    public static async Task SnapshotStoreAsync(Func<IRefSnapshotStore> open)
    {
        var repo = CanonicalRepositoryId.FromRemote("https://example.org/team/project.git");
        const string branch = "refs/heads/feature/demo";
        var writer = open();
        var restarted = open();
        static async IAsyncEnumerable<RefSnapshotSeed> Interrupted()
        {
            yield return new(branch, TestData.Sha1);
            await Task.Yield();
            throw new IOException("Observation interrupted");
        }
        await Assert.ThrowsAsync<IOException>(() => writer.TrySeedBaselineAsync(repo, Interrupted()).AsTask());
        Assert.False(await restarted.IsBaselineSeededAsync(repo));
        RefSnapshotSeed[] retry = [new(branch, TestData.Sha1Next), new("refs/tags/v1", TestData.Sha1)];
        Assert.True(await restarted.TrySeedBaselineAsync(repo, retry.ToAsyncEnumerable()));
        Assert.True(await writer.IsBaselineSeededAsync(repo));
        var a = await restarted.ReadRefAsync(repo, branch);
        Assert.Equal(TestData.Sha1, a!.ObjectId);
        var b = await writer.TryCompareAndSwapRefAsync(repo, branch, a.Version, TestData.Sha1Next);
        Assert.True(b.Saved);
        var fresh = open();
        Assert.Equal(b.Snapshot, await fresh.ReadRefAsync(repo, branch));
        var stale = await restarted.TryCompareAndSwapRefAsync(repo, branch, a.Version, null);
        Assert.Equal(RefSnapshotSaveStatus.ConflictModified, stale.Status);
        Assert.Equal(b.Snapshot, stale.Snapshot);
        Assert.False((await restarted.TryCompareAndSwapRefAsync(repo, "refs/heads/new", a.Version, TestData.Sha1)).Saved);
        Assert.False((await restarted.TryCompareAndSwapRefAsync(repo, branch, null, TestData.Sha1)).Saved);
        Assert.True((await writer.TryCompareAndSwapRefAsync(repo, branch, b.Snapshot!.Version, null)).Saved);
        Assert.False((await fresh.ReadRefAsync(repo, branch))!.IsActive);
        Assert.Equal("refs/tags/v1", Assert.Single(await fresh.ListActiveRefsAsync(repo).ToListAsync()).RefName);
    }

    public static async Task DeduplicatorAsync(Func<TestClock, ISignalDeduplicator> open)
    {
        var clock = new TestClock();
        var ttl = TimeSpan.FromMinutes(1);
        ValueTask<SignalDeduplicationResult> Reserve() => open(clock).TryReserveAsync("transition", ttl, ttl, default);
        var first = (await Reserve()).Reservation!;
        Assert.Equal(SignalDeduplicationStatus.InFlight, (await Reserve()).Status);
        clock.Now += ttl * 2;
        var next = (await Reserve()).Reservation!;
        // The expired owner's commit must fail the same way in every provider; the writer treats it as a retry.
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.CommitAsync(default).AsTask());
        await first.AbandonAsync(default);
        Assert.Equal(SignalDeduplicationStatus.InFlight, (await Reserve()).Status);
        await next.CommitAsync(default);
        await next.DisposeAsync();
        Assert.Equal(SignalDeduplicationStatus.DuplicateCommitted, (await Reserve()).Status);
        clock.Now += ttl * 2;
        await (await Reserve()).Reservation!.DisposeAsync();
        var retry = await Reserve();
        Assert.Equal(SignalDeduplicationStatus.Reserved, retry.Status);
        await retry.Reservation!.DisposeAsync();
    }
}
