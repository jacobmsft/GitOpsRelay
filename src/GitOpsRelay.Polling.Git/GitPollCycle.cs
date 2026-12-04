using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Polling.Git;

public sealed class GitPollCycle(
    string remote,
    RepositoryReference repository,
    IGitRefReader reader,
    IRefSnapshotStore store,
    RefSnapshotDiffEngine detector,
    RefTransitionWriter writer,
    TimeProvider clock,
    IDistributedPollLeaseProvider? leases = null,
    TimeSpan? leaseDuration = null,
    TrackedRefs trackedRefs = TrackedRefs.All) : ISkippablePollCycle
{
    private readonly RepositoryReference _repository = repository.WithNormalizedIdentity();
    private readonly CanonicalRepositoryId _id = CanonicalRepositoryId.FromRemote(repository.CloneUrl);

    /// <summary>Which refs this repository's polls and webhooks save and report.</summary>
    public TrackedRefs TrackedRefs => trackedRefs;

    public async ValueTask RunOnceAsync(CancellationToken cancellationToken) => await TryRunOnceAsync(cancellationToken);

    /// <summary>
    /// Polls the repository once and returns true. With a lease provider, returns false without polling when
    /// another relay instance holds this repository's lease, and stops if the lease is lost mid-poll.
    /// </summary>
    public async ValueTask<bool> TryRunOnceAsync(CancellationToken cancellationToken)
    {
        if (leases is null)
        {
            await PollAsync(cancellationToken);
            return true;
        }

        await using var lease = await leases.TryAcquireAsync(_id.Value, leaseDuration ?? TimeSpan.FromMinutes(1), cancellationToken);
        if (lease is null) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.LeaseLostToken);
        await PollAsync(linked.Token);
        return true;
    }

    private async ValueTask PollAsync(CancellationToken cancellationToken)
    {
        var seeded = await store.IsBaselineSeededAsync(_id, cancellationToken);
        var previous = new Dictionary<string, RefSnapshot>(StringComparer.Ordinal);
        if (seeded)
        {
            await foreach (var snapshot in store.ListActiveRefsAsync(_id, cancellationToken))
                previous.Add(snapshot.RefName, snapshot);
        }

        var advertised = await reader.ReadAsync(remote, cancellationToken);
        var observed = RefSnapshotDiffEngine.NormalizeSnapshot(trackedRefs.Select(advertised));
        if (!seeded)
        {
            var seeds = observed.Select(pair => new RefSnapshotSeed(pair.Key, pair.Value)).ToAsyncEnumerable();
            if (!await store.TrySeedBaselineAsync(_id, seeds, cancellationToken))
                throw new InvalidOperationException("The initial ref baseline is incomplete.");
            return;
        }

        // Saved refs that are no longer tracked keep their state, so narrowing what is tracked, or a renamed
        // default branch, reports no deletions.
        foreach (var name in previous.Keys.Where(name => !trackedRefs.Includes(name, advertised.DefaultBranch)).ToList())
            previous.Remove(name);

        var ingestion = new IngestionInfo { Mode = "poll", ObservedAt = clock.GetUtcNow() };
        var signals = await detector.DiffAsync(_repository with { DefaultBranch = advertised.DefaultBranch }, ingestion,
            previous.ToDictionary(p => p.Key, p => p.Value.ObjectId!, StringComparer.Ordinal),
            observed, BaselineSeedMode.Silent, cancellationToken: cancellationToken);
        foreach (var group in signals.GroupBy(s => s.Data.Change!.Ref, StringComparer.Ordinal))
        {
            // A recreated ref may have a versioned deletion marker that active enumeration omitted.
            if (!previous.TryGetValue(group.Key, out var before))
            {
                before = await store.ReadRefAsync(_id, group.Key, cancellationToken);
                if (before is { IsActive: true })
                    throw new InvalidOperationException("Ref was concurrently created; re-poll required.");
            }
            observed.TryGetValue(group.Key, out var after);
            await writer.WriteAsync(_id, group.Key, before?.Version, after, group, cancellationToken);
        }
    }

    /// <summary>
    /// Re-reads one ref from Git and records any change through the same path as polling.
    /// Used when a notification names a ref but not its commit (GitHub create and delete events),
    /// or doesn't say whether the ref is the default branch. Does nothing for a ref that isn't tracked.
    /// </summary>
    public async ValueTask ReconcileRefAsync(string refName, IngestionInfo ingestion, CancellationToken cancellationToken)
    {
        // Read saved state before Git, as polling does: if another delivery advances the ref meanwhile,
        // the write below fails its version check instead of replacing newer state with an older commit.
        var before = await store.ReadRefAsync(_id, refName, cancellationToken);
        var advertised = await reader.ReadAsync(remote, cancellationToken);
        if (!trackedRefs.Includes(refName, advertised.DefaultBranch)) return;
        var observed = RefSnapshotDiffEngine.NormalizeSnapshot(advertised.Refs);
        observed.TryGetValue(refName, out var after);
        var previous = new Dictionary<string, string>(StringComparer.Ordinal);
        if (before?.ObjectId is { } beforeSha) previous[refName] = beforeSha;
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        if (after is not null) current[refName] = after;
        var signals = await detector.DiffAsync(_repository with { DefaultBranch = advertised.DefaultBranch }, ingestion,
            previous, current, BaselineSeedMode.Silent, cancellationToken: cancellationToken);
        if (signals.Count != 0)
            await writer.WriteAsync(_id, refName, before?.Version, after, signals, cancellationToken);
    }
}
