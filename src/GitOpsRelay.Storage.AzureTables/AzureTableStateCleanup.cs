using Azure;
using Azure.Data.Tables;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Storage.AzureTables;

/// <summary>
/// Cleanup for the relay's table. Every delete is ETag-conditional, so a row another relay changed after
/// this run read it is left alone. To remove a repository, cleanup holds its poll lease, so no relay polls it
/// meanwhile, and deletes its baseline first, so a relay that marked it since the read stops the removal
/// before anything is lost. If a removal stops after that, a later run finds the ref rows left without a
/// baseline and finishes it. Until then they do no harm: a poll would start a new baseline from them.
/// </summary>
public sealed class AzureTableStateCleanup(TableClient table, TimeProvider clock) : IStateCleanup
{
    private const string LastPolled = "LastPolled";
    private const int MaxBatchSize = 100;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private readonly AzureTablePollLeaseProvider _leases = new(table, clock);

    public async ValueTask MarkPolledAsync(CanonicalRepositoryId repositoryId, CancellationToken cancellationToken)
    {
        var row = new TableEntity(TableKeys.Hash(repositoryId.Value), AzureTableRefSnapshotStore.BaselineRowKey)
        {
            [LastPolled] = clock.GetUtcNow()
        };
        try { await table.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Merge, cancellationToken); }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // No baseline yet: the repository's first poll creates it.
        }
    }

    public async ValueTask<StateCleanupResult> CleanUpAsync(StateCleanupPolicy policy, CancellationToken cancellationToken)
    {
        var expired = await DeleteEachAsync(TableClient.CreateQueryFilter(
            $"(Kind eq {TableRowKind.Dedup} or Kind eq {TableRowKind.Lock}) and Expires lt {policy.ExpiredBefore}"),
            cancellationToken);
        var deletedRefs = await DeleteEachAsync(TableClient.CreateQueryFilter(
            $"Kind eq {TableRowKind.Ref} and Active eq {false} and Timestamp lt {policy.DeletedRefsBefore}"),
            cancellationToken);
        var repositories = 0;
        if (policy.NotPolledSince is { } cutoff)
        {
            var baselines = table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"Kind eq {TableRowKind.Baseline}"),
                cancellationToken: cancellationToken);
            await foreach (var baseline in baselines)
            {
                // A baseline written since the last mark counts from when it was written.
                var lastPolled = baseline.GetDateTimeOffset(LastPolled) ?? baseline.Timestamp ?? DateTimeOffset.MaxValue;
                if (lastPolled < cutoff && baseline.GetString("Repository") is { } repository
                    && await TryRemoveRepositoryAsync(repository, baseline.PartitionKey, baseline.ETag, cancellationToken))
                    repositories++;
            }
            await FinishInterruptedRemovalsAsync(cutoff, cancellationToken);
        }

        return new(expired, deletedRefs, repositories);
    }

    private async Task<int> DeleteEachAsync(string filter, CancellationToken cancellationToken)
    {
        var deleted = 0;
        await foreach (var row in table.QueryAsync<TableEntity>(filter, cancellationToken: cancellationToken))
        {
            try
            {
                await table.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, cancellationToken);
                deleted++;
            }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                // Another relay deleted or renewed it first.
            }
        }
        return deleted;
    }

    private async Task<bool> TryRemoveRepositoryAsync(string repository, string partition, ETag? baseline,
        CancellationToken cancellationToken)
    {
        await using var lease = await _leases.TryAcquireAsync(repository, LeaseDuration, cancellationToken);
        if (lease is null) return false;
        if (baseline is { } version)
        {
            try { await table.DeleteEntityAsync(partition, AzureTableRefSnapshotStore.BaselineRowKey, version, cancellationToken); }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                return false; // A relay marked or removed it since it was read.
            }
        }
        else if (await HasBaselineAsync(partition, cancellationToken))
        {
            return false; // A relay polled it again.
        }

        var rows = new List<TableEntity>();
        var others = table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {partition}"),
            cancellationToken: cancellationToken);
        await foreach (var row in others) rows.Add(row);
        foreach (var batch in rows.Chunk(MaxBatchSize))
        {
            if (lease.LeaseLostToken.IsCancellationRequested) break;
            try
            {
                await table.SubmitTransactionAsync(
                    batch.Select(row => new TableTransactionAction(TableTransactionActionType.Delete, row, row.ETag)),
                    cancellationToken);
            }
            catch (TableTransactionFailedException)
            {
                // A webhook changed a row since it was read. Without the baseline the rows are harmless, and
                // the next run finishes the removal.
            }
        }
        return true;
    }

    // A removal that stopped after deleting the baseline leaves ref rows that no baseline covers. Only rows older
    // than the cutoff are checked, so a new repository whose first poll is still writing its refs is left alone.
    private async Task FinishInterruptedRemovalsAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var checkedPartitions = new HashSet<string>(StringComparer.Ordinal);
        var rows = table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter(
            $"Kind eq {TableRowKind.Ref} and Timestamp lt {cutoff}"), select: ["PartitionKey", "Repository"],
            cancellationToken: cancellationToken);
        await foreach (var row in rows)
        {
            if (checkedPartitions.Add(row.PartitionKey) && row.GetString("Repository") is { } repository
                && !await HasBaselineAsync(row.PartitionKey, cancellationToken))
                await TryRemoveRepositoryAsync(repository, row.PartitionKey, null, cancellationToken);
        }
    }

    private async Task<bool> HasBaselineAsync(string partition, CancellationToken cancellationToken) =>
        (await table.GetEntityIfExistsAsync<TableEntity>(partition, AzureTableRefSnapshotStore.BaselineRowKey,
            cancellationToken: cancellationToken)).HasValue;
}
