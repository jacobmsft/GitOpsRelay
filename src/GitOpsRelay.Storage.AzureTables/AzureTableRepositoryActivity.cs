using Azure;
using Azure.Data.Tables;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Storage.AzureTables;

/// <summary>
/// Keeps each repository's last scheduled check on its baseline row, so cleanup removes it with the repository.
/// Reading takes two queries that return only the columns needed: every baseline row, one per repository, and
/// the ref rows written since the cutoff, which are few when most repositories are quiet.
/// </summary>
public sealed class AzureTableRepositoryActivity(TableClient table) : IRepositoryActivity
{
    private const string LastChecked = "LastChecked";

    public async ValueTask<RepositoryActivity> ReadAsync(DateTimeOffset changedSince, CancellationToken cancellationToken)
    {
        var lastChecked = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var baselines = table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"Kind eq {TableRowKind.Baseline}"),
            select: ["Repository", LastChecked], cancellationToken: cancellationToken);
        await foreach (var row in baselines)
        {
            if (row.GetString("Repository") is { } repository && row.GetDateTimeOffset(LastChecked) is { } at)
                lastChecked[repository] = at;
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        var refs = table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter(
            $"Kind eq {TableRowKind.Ref} and Timestamp ge {changedSince}"), select: ["Repository"],
            cancellationToken: cancellationToken);
        await foreach (var row in refs)
        {
            if (row.GetString("Repository") is { } repository) changed.Add(repository);
        }
        return new(lastChecked, changed);
    }

    public async ValueTask MarkCheckedAsync(string repositoryId, DateTimeOffset checkedAt,
        CancellationToken cancellationToken)
    {
        var row = new TableEntity(TableKeys.Hash(repositoryId), AzureTableRefSnapshotStore.BaselineRowKey)
        {
            [LastChecked] = checkedAt
        };
        try { await table.UpdateEntityAsync(row, ETag.All, TableUpdateMode.Merge, cancellationToken); }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // No baseline: another relay is still taking the first look, or cleanup just removed the repository.
        }
    }
}
