using GitOpsRelay.Core.Queues;
using GitOpsRelay.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace GitOpsRelay.Queues.Sqlite;

/// <summary>
/// A named queue in a local SQLite file, with the same lease semantics as the Azure Storage Queue
/// adapter: a received message is hidden until its lease expires, completing deletes it, and
/// abandoning or disposing an unsettled lease makes it visible again. Unlike Storage Queues, it can
/// move a message to a dead-letter table. Delivery is at least once.
/// Settling needs only the message ID and the receipt from the receive that leased it, so the
/// relay's HTTP pull API can settle a lease in a later request without keeping it in memory.
/// </summary>
public sealed class SqliteSignalQueue : ISignalQueuePublisher, ISignalQueueConsumer
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS queue_messages (
            id TEXT PRIMARY KEY,
            queue TEXT NOT NULL,
            body BLOB NOT NULL,
            enqueued_at INTEGER NOT NULL,
            visible_at INTEGER NOT NULL,
            dequeue_count INTEGER NOT NULL,
            receipt TEXT NULL);
        CREATE INDEX IF NOT EXISTS queue_messages_ready ON queue_messages (queue, visible_at);
        CREATE TABLE IF NOT EXISTS queue_dead_letters (
            id TEXT PRIMARY KEY,
            queue TEXT NOT NULL,
            body BLOB NOT NULL,
            enqueued_at INTEGER NOT NULL,
            dead_lettered_at INTEGER NOT NULL,
            dequeue_count INTEGER NOT NULL,
            reason TEXT NOT NULL,
            description TEXT NULL);
        """;

    private readonly SqliteDatabase _database;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _visibility;

    public SqliteSignalQueue(SqliteDatabase database, string name, TimeProvider clock, TimeSpan? visibilityTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _database = database;
        Name = name;
        _clock = clock;
        _visibility = visibilityTimeout ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_visibility, TimeSpan.Zero, nameof(visibilityTimeout));
    }

    public string Name { get; }

    public SignalQueueCapabilities Capabilities =>
        SignalQueueCapabilities.DelayedRetry | SignalQueueCapabilities.DeadLetter | SignalQueueCapabilities.LeaseRenewal;

    public async ValueTask<SignalPublishResult> PublishAsync(SignalQueueMessage message, CancellationToken cancellationToken)
    {
        if (message.RejectIfRoutedElsewhere(Name) is { } misrouted) return misrouted;
        var id = Guid.CreateVersion7().ToString("N");
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        try
        {
            await using var connection = await _database.OpenAsync(Schema, cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO queue_messages (id, queue, body, enqueued_at, visible_at, dequeue_count)
                VALUES ($id, $queue, $body, $now, $now, 0)
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$queue", Name);
            command.Parameters.AddWithValue("$body", message.ToJsonBytes());
            command.Parameters.AddWithValue("$now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return new(true, id);
        }
        catch (SqliteException ex)
        {
            return new(false, Error: $"SQLite queue write failed ({ex.SqliteErrorCode}).");
        }
    }

    public ValueTask<IReadOnlyList<SignalPublishResult>> PublishBatchAsync(
        IReadOnlyCollection<SignalQueueMessage> messages, CancellationToken cancellationToken) =>
        this.PublishEachAsync(messages, cancellationToken);

    public async ValueTask<IReadOnlyList<ISignalMessageLease>> ReceiveAsync(int maximumMessages,
        TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
        await ReceiveLeasesAsync(maximumMessages, maxWaitTime, cancellationToken);

    /// <summary>Like <see cref="ReceiveAsync"/>, but returns each lease's receipt for later settlement.</summary>
    public ValueTask<IReadOnlyList<SqliteMessageLease>> ReceiveLeasesAsync(int maximumMessages,
        TimeSpan? maxWaitTime = null, CancellationToken cancellationToken = default) =>
        SignalQueueProviders.ReceiveWithWaitAsync(maximumMessages, maxWaitTime,
            token => TryReceiveAsync(maximumMessages, token), cancellationToken);

    /// <summary>Deletes the message. Throws <see cref="InvalidOperationException"/> if the lease was lost.</summary>
    public Task CompleteAsync(string messageId, string receipt, CancellationToken cancellationToken) =>
        SettleAsync("DELETE FROM queue_messages WHERE id = $id AND receipt = $receipt", messageId, receipt, cancellationToken);

    /// <summary>Makes the message visible again after <paramref name="retryDelay"/>.</summary>
    public Task AbandonAsync(string messageId, string receipt, TimeSpan retryDelay, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        return SettleAsync("UPDATE queue_messages SET visible_at = $visible, receipt = NULL WHERE id = $id AND receipt = $receipt",
            messageId, receipt, cancellationToken, ("$visible", (_clock.GetUtcNow() + retryDelay).ToUnixTimeMilliseconds()));
    }

    /// <summary>Moves the message to the dead-letter table so it is no longer delivered.</summary>
    public Task DeadLetterAsync(string messageId, string receipt, string reason, string? description,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return SettleAsync("""
            INSERT INTO queue_dead_letters (id, queue, body, enqueued_at, dead_lettered_at, dequeue_count, reason, description)
            SELECT id, queue, body, enqueued_at, $now, dequeue_count, $reason, $description
            FROM queue_messages WHERE id = $id AND receipt = $receipt;
            DELETE FROM queue_messages WHERE id = $id AND receipt = $receipt;
            """, messageId, receipt, cancellationToken, ("$now", _clock.GetUtcNow().ToUnixTimeMilliseconds()),
            ("$reason", reason), ("$description", description));
    }

    /// <summary>Extends the lease by the queue's visibility timeout and returns the new expiry.</summary>
    public async Task<DateTimeOffset> RenewAsync(string messageId, string receipt, CancellationToken cancellationToken)
    {
        var until = _clock.GetUtcNow() + _visibility;
        await SettleAsync("UPDATE queue_messages SET visible_at = $until WHERE id = $id AND receipt = $receipt",
            messageId, receipt, cancellationToken, ("$until", until.ToUnixTimeMilliseconds()));
        return until;
    }

    // One UPDATE claims the oldest visible messages atomically, so two consumers can't receive the same one.
    private async Task<IReadOnlyList<SqliteMessageLease>> TryReceiveAsync(int maximumMessages, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var receipt = Guid.NewGuid().ToString("N");
        await using var connection = await _database.OpenAsync(Schema, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE queue_messages SET visible_at = $until, dequeue_count = dequeue_count + 1, receipt = $receipt
            WHERE id IN (SELECT id FROM queue_messages WHERE queue = $queue AND visible_at <= $now ORDER BY rowid LIMIT $max)
            RETURNING rowid, id, body, enqueued_at, dequeue_count, visible_at
            """;
        command.Parameters.AddWithValue("$until", (now + _visibility).ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$receipt", receipt);
        command.Parameters.AddWithValue("$queue", Name);
        command.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$max", maximumMessages);
        var leases = new List<(long Order, SqliteMessageLease Lease)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            leases.Add((reader.GetInt64(0), new SqliteMessageLease(this, reader.GetString(1), receipt, (byte[])reader.GetValue(2),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)), checked((int)reader.GetInt64(4)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)))));
        }
        return leases.OrderBy(item => item.Order).Select(item => item.Lease).ToArray();
    }

    private async Task SettleAsync(string sql, string messageId, string receipt, CancellationToken cancellationToken,
        params (string Name, object? Value)[] parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt);
        await using var connection = await _database.OpenAsync(Schema, cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", messageId);
        command.Parameters.AddWithValue("$receipt", receipt);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var changed = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        // Zero rows changed means the receipt no longer matches: the lease expired and another consumer has it.
        if (changed == 0) throw new InvalidOperationException("The message lease expired and another consumer received it.");
    }
}
