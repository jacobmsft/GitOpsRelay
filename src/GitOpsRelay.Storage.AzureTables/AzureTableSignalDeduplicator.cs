using Azure;
using Azure.Data.Tables;
using GitOpsRelay.Core.Normalization;
using GitOpsRelay.Core.State;

namespace GitOpsRelay.Storage.AzureTables;

public sealed class AzureTableSignalDeduplicator(TableClient table, TimeProvider clock) : ISignalDeduplicator
{
    public async ValueTask<SignalDeduplicationResult> TryReserveAsync(string idempotencyKey, TimeSpan reservationTtl,
        TimeSpan retentionWindow, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(reservationTtl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retentionWindow, TimeSpan.Zero);
        var key = IdempotencyKey.Create(idempotencyKey);
        var partition = "dedup-" + key.Substring(3, 2);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await table.GetEntityIfExistsAsync<TableEntity>(partition, key, cancellationToken: cancellationToken);
            var current = read.HasValue ? read.Value : null;
            var now = clock.GetUtcNow();
            if (current is not null && current.GetDateTimeOffset("Expires") is { } expires && expires > now)
                return current.GetBoolean("Committed") == true
                    ? new(SignalDeduplicationStatus.DuplicateCommitted)
                    : new(SignalDeduplicationStatus.InFlight, RetryAfter: expires - now);
            var row = new TableEntity(partition, key)
            {
                [TableRowKind.Column] = TableRowKind.Dedup, ["Committed"] = false, ["Expires"] = now + reservationTtl
            };
            try
            {
                var response = current is null
                    ? await table.AddEntityAsync(row, cancellationToken)
                    : await table.UpdateEntityAsync(row, current.ETag, TableUpdateMode.Replace, cancellationToken);
                row.ETag = response.Headers.ETag ?? throw new InvalidDataException("Missing reservation version.");
                return new(SignalDeduplicationStatus.Reserved, new Reservation(table, row, clock, retentionWindow));
            }
            catch (RequestFailedException ex) when (ex.ErrorCode is "EntityAlreadyExists" or "ResourceNotFound" || ex.Status == 412)
            {
                // Another caller won or released the reservation. Read its current state.
            }
        }
    }

    private sealed class Reservation(TableClient table, TableEntity row, TimeProvider clock, TimeSpan retention)
        : ISignalDeduplicationReservation
    {
        private bool _finished;

        public async ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            if (_finished) return;
            row["Committed"] = true;
            row["Expires"] = clock.GetUtcNow() + retention;
            try { await table.UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, cancellationToken); }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                // Another caller replaced the expired reservation. Report it as the SQLite store does.
                throw new InvalidOperationException("The reservation expired before it was committed.", ex);
            }
            _finished = true;
        }

        public async ValueTask AbandonAsync(CancellationToken cancellationToken)
        {
            if (_finished) return;
            try { await table.DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, cancellationToken); }
            catch (RequestFailedException ex) when (ex.Status is 404 or 412)
            {
                // Never delete a replacement owner's row or an already committed write.
            }
            _finished = true;
        }
    }
}
