using GitOpsRelay.Contracts;

namespace GitOpsRelay.Core.State;

/// <summary>
/// Keeps saved state from growing forever. Each storage backend implements it once, because it covers the
/// snapshot store, the deduplicator and the poll leases together. Safe to run from several relays at once.
/// </summary>
public interface IStateCleanup
{
    /// <summary>
    /// Records that a relay still polls this repository, so cleanup keeps its state. Does nothing until
    /// the repository's baseline exists.
    /// </summary>
    ValueTask MarkPolledAsync(CanonicalRepositoryId repositoryId, CancellationToken cancellationToken);

    /// <summary>Deletes the state <paramref name="policy"/> says nothing needs anymore.</summary>
    ValueTask<StateCleanupResult> CleanUpAsync(StateCleanupPolicy policy, CancellationToken cancellationToken);
}

/// <summary>What a cleanup run may delete.</summary>
/// <param name="ExpiredBefore">Dedup records and poll leases that expired before this time.</param>
/// <param name="DeletedRefsBefore">Markers for branches and tags that were deleted before this time.</param>
/// <param name="NotPolledSince">
/// Every row of a repository no relay has polled since this time. Null keeps all repositories.
/// </param>
public sealed record StateCleanupPolicy(DateTimeOffset ExpiredBefore, DateTimeOffset DeletedRefsBefore,
    DateTimeOffset? NotPolledSince);

/// <summary>How much a cleanup run deleted.</summary>
public sealed record StateCleanupResult(int ExpiredRecords, int DeletedRefs, int Repositories)
{
    public static StateCleanupResult None { get; } = new(0, 0, 0);
}
