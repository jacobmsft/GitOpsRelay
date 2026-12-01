using Azure;
using Azure.Data.Tables;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Storage.AzureTables;

/// <summary>
/// One row per repository records which relay instance may poll it and until when. Acquire, renew
/// and release use ETag-conditional writes, so two instances can never both believe they hold it.
/// </summary>
public sealed class AzureTablePollLeaseProvider(TableClient table, TimeProvider clock) : IDistributedPollLeaseProvider
{
    private const string Partition = "poll-lease";

    public async ValueTask<IDistributedPollLease?> TryAcquireAsync(string canonicalRepositoryId, TimeSpan duration,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRepositoryId);
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.FromSeconds(1));
        var rowKey = TableKeys.Hash(canonicalRepositoryId);
        var read = await table.GetEntityIfExistsAsync<TableEntity>(Partition, rowKey, cancellationToken: cancellationToken);
        var current = read.HasValue ? read.Value : null;
        var now = clock.GetUtcNow();
        if (current?.GetDateTimeOffset("Expires") is { } expires && expires > now) return null;

        var row = new TableEntity(Partition, rowKey)
        {
            [TableRowKind.Column] = TableRowKind.Lock, ["Repository"] = canonicalRepositoryId,
            ["Owner"] = Guid.NewGuid().ToString("N"), ["Expires"] = now + duration
        };
        try
        {
            var response = current is null
                ? await table.AddEntityAsync(row, cancellationToken)
                : await table.UpdateEntityAsync(row, current.ETag, TableUpdateMode.Replace, cancellationToken);
            row.ETag = response.Headers.ETag ?? throw new InvalidDataException("Missing lease version.");
            return new Lease(table, row, clock, duration);
        }
        catch (RequestFailedException ex) when (ex.ErrorCode is "EntityAlreadyExists" or "ResourceNotFound" || ex.Status == 412)
        {
            return null; // Another instance acquired it first.
        }
    }

    private sealed class Lease : IDistributedPollLease
    {
        private readonly TableClient _table;
        private readonly TableEntity _row;
        private readonly TimeProvider _clock;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _lost = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _renewal;

        public Lease(TableClient table, TableEntity row, TimeProvider clock, TimeSpan duration)
        {
            _table = table;
            _row = row;
            _clock = clock;
            _renewal = RenewUntilStoppedAsync(duration);
        }

        public CancellationToken LeaseLostToken => _lost.Token;

        public async ValueTask<bool> RenewAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_lost.IsCancellationRequested) return false;
                _row["Expires"] = _clock.GetUtcNow() + duration;
                try
                {
                    var response = await _table.UpdateEntityAsync(_row, _row.ETag, TableUpdateMode.Replace, cancellationToken);
                    _row.ETag = response.Headers.ETag ?? throw new InvalidDataException("Missing lease version.");
                    return true;
                }
                catch (RequestFailedException ex) when (ex.Status is 404 or 412)
                {
                    await _lost.CancelAsync();
                    return false;
                }
            }
            finally { _gate.Release(); }
        }

        // Renew at a third of the duration so one slow or failed renewal still leaves time before expiry.
        private async Task RenewUntilStoppedAsync(TimeSpan duration)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(duration / 3, _clock, _stop.Token);
                    if (!await RenewAsync(duration, _stop.Token)) return;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception)
            {
                // If renewal can't be confirmed, stop polling rather than risk two pollers.
                await _lost.CancelAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _renewal;
            await _gate.WaitAsync();
            try
            {
                if (!_lost.IsCancellationRequested)
                {
                    try { await _table.DeleteEntityAsync(_row.PartitionKey, _row.RowKey, _row.ETag); }
                    catch (RequestFailedException ex) when (ex.Status is 404 or 412) { }
                }
            }
            finally
            {
                _gate.Release();
                _stop.Dispose();
                _lost.Dispose();
                _gate.Dispose();
            }
        }
    }
}
