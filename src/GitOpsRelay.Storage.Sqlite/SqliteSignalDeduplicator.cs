using GitOpsRelay.Core.State;

namespace GitOpsRelay.Storage.Sqlite;

/// <summary>
/// Local-development deduplicator with the same semantics as the Azure Tables one: expiring
/// in-flight reservations, committed records kept for the retention window, and an owner token so a
/// caller whose reservation expired can't commit or delete a newer caller's reservation.
/// </summary>
public sealed class SqliteSignalDeduplicator(SqliteDatabase database, TimeProvider clock) : ISignalDeduplicator
{
    public async ValueTask<SignalDeduplicationResult> TryReserveAsync(string idempotencyKey, TimeSpan reservationTtl,
        TimeSpan retentionWindow, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(reservationTtl, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retentionWindow, TimeSpan.Zero);
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var now = clock.GetUtcNow();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT committed, expires FROM dedup WHERE key = $key";
            read.Parameters.AddWithValue("$key", idempotencyKey);
            await using var row = await read.ExecuteReaderAsync(cancellationToken);
            if (await row.ReadAsync(cancellationToken))
            {
                var expires = DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1));
                if (expires > now)
                {
                    return row.GetInt64(0) == 1
                        ? new(SignalDeduplicationStatus.DuplicateCommitted)
                        : new(SignalDeduplicationStatus.InFlight, RetryAfter: expires - now);
                }
            }
        }

        var owner = Guid.NewGuid().ToString("N");
        await using (var write = connection.CreateCommand())
        {
            write.CommandText = """
                INSERT INTO dedup (key, owner, committed, expires) VALUES ($key, $owner, 0, $expires)
                ON CONFLICT (key) DO UPDATE SET owner = excluded.owner, committed = 0, expires = excluded.expires
                """;
            write.Parameters.AddWithValue("$key", idempotencyKey);
            write.Parameters.AddWithValue("$owner", owner);
            write.Parameters.AddWithValue("$expires", (now + reservationTtl).ToUnixTimeMilliseconds());
            await write.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new(SignalDeduplicationStatus.Reserved, new Reservation(database, clock, idempotencyKey, owner, retentionWindow));
    }

    private sealed class Reservation(SqliteDatabase database, TimeProvider clock, string key, string owner,
        TimeSpan retention) : ISignalDeduplicationReservation
    {
        private bool _finished;

        public async ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            if (_finished) return;
            await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE dedup SET committed = 1, expires = $expires
                WHERE key = $key AND owner = $owner AND committed = 0
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$owner", owner);
            command.Parameters.AddWithValue("$expires", (clock.GetUtcNow() + retention).ToUnixTimeMilliseconds());
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("The reservation expired before it was committed.");
            _finished = true;
        }

        public async ValueTask AbandonAsync(CancellationToken cancellationToken)
        {
            if (_finished) return;
            await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM dedup WHERE key = $key AND owner = $owner AND committed = 0";
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$owner", owner);
            await command.ExecuteNonQueryAsync(cancellationToken);
            _finished = true;
        }
    }
}
