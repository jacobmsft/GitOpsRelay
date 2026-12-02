using System.Runtime.CompilerServices;
using Azure;
using Azure.Data.Tables;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Storage.AzureTables;

public sealed class AzureTableRefSnapshotStore(TableClient table) : IRefSnapshotStore
{
    internal const string BaselineRowKey = "baseline";

    private static string Key(string value) => TableKeys.Hash(value);

    public async IAsyncEnumerable<RefSnapshot> ListActiveRefsAsync(CanonicalRepositoryId repositoryId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var partition = Key(repositoryId.Value);
        var filter = TableClient.CreateQueryFilter($"PartitionKey eq {partition} and Active eq true");
        await foreach (var row in table.QueryAsync<TableEntity>(filter, cancellationToken: cancellationToken))
            yield return Snapshot(row);
    }

    public async ValueTask<RefSnapshot?> ReadRefAsync(CanonicalRepositoryId repositoryId, string refName,
        CancellationToken cancellationToken = default)
    {
        var row = await table.GetEntityIfExistsAsync<TableEntity>(Key(repositoryId.Value), Key(refName),
            cancellationToken: cancellationToken);
        return row.HasValue && row.Value is { } entity ? Snapshot(entity) : null;
    }

    public async ValueTask<RefSnapshotSaveResult> TryCompareAndSwapRefAsync(CanonicalRepositoryId repositoryId,
        string refName, string? expectedVersion, string? objectId, CancellationToken cancellationToken = default)
    {
        if (expectedVersion is "*" or "")
            throw new ArgumentException("Expected a concrete ETag or null.", nameof(expectedVersion));
        var row = new TableEntity(Key(repositoryId.Value), Key(refName))
        {
            [TableRowKind.Column] = TableRowKind.Ref,
            ["Repository"] = repositoryId.Value, ["RefName"] = refName, ["Active"] = objectId is not null
        };
        if (objectId is not null) row["ObjectId"] = objectId;
        try
        {
            var response = expectedVersion is null
                ? await table.AddEntityAsync(row, cancellationToken)
                : await table.UpdateEntityAsync(row, new ETag(expectedVersion), TableUpdateMode.Replace, cancellationToken);
            row.ETag = response.Headers.ETag ?? throw new InvalidDataException("Table write returned no version.");
            return new(RefSnapshotSaveStatus.Saved, Snapshot(row));
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == "EntityAlreadyExists" || ex.Status == 412
            || ex.ErrorCode == "ResourceNotFound" && expectedVersion is not null)
        {
            var current = await ReadRefAsync(repositoryId, refName, cancellationToken);
            return new(current is null or { IsActive: false } ? RefSnapshotSaveStatus.ConflictDeleted
                : RefSnapshotSaveStatus.ConflictModified, current);
        }
    }

    public async ValueTask<bool> IsBaselineSeededAsync(CanonicalRepositoryId repositoryId,
        CancellationToken cancellationToken = default) =>
        (await table.GetEntityIfExistsAsync<TableEntity>(Key(repositoryId.Value), BaselineRowKey,
            cancellationToken: cancellationToken)).HasValue;

    public async ValueTask<bool> TrySeedBaselineAsync(CanonicalRepositoryId repositoryId,
        IAsyncEnumerable<RefSnapshotSeed> refs, CancellationToken cancellationToken = default)
    {
        if (await IsBaselineSeededAsync(repositoryId, cancellationToken)) return true;
        await foreach (var seed in refs.WithCancellation(cancellationToken))
            await TryCompareAndSwapRefAsync(repositoryId, seed.RefName, null, seed.ObjectId, cancellationToken);
        try
        {
            await table.AddEntityAsync(new TableEntity(Key(repositoryId.Value), BaselineRowKey)
            {
                [TableRowKind.Column] = TableRowKind.Baseline, ["Repository"] = repositoryId.Value
            }, cancellationToken);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode == "EntityAlreadyExists")
        {
            // Another complete seed won the insert.
        }
        return true;
    }

    private static RefSnapshot Snapshot(TableEntity row) =>
        new(row.GetString("Repository"), row.GetString("RefName"), row.GetString("ObjectId"), row.ETag.ToString());
}
