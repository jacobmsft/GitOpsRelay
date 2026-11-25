using GitOpsRelay.Core.Queues;
using GitOpsRelay.Queues.Sqlite;
using GitOpsRelay.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace GitOpsRelay.IntegrationTests;

public sealed class SqliteQueueTests
{
    [Fact]
    public Task DeliversUntilCompleted() => TestSqlite.WithDatabaseAsync(path =>
        QueueContract.DeliversUntilCompletedAsync(
            new SqliteSignalQueue(new SqliteDatabase(path), "signals", TimeProvider.System),
            new SqliteSignalQueue(new SqliteDatabase(path), "signals", TimeProvider.System, TimeSpan.FromSeconds(1))));

    [Fact]
    public Task DeadLetteredMessagesLeaveTheQueueAndQueuesAreSeparate() => TestSqlite.WithDatabaseAsync(async path =>
    {
        var queue = new SqliteSignalQueue(new SqliteDatabase(path), "signals", TimeProvider.System);
        var other = new SqliteSignalQueue(new SqliteDatabase(path), "other", TimeProvider.System);
        var message = new SignalQueueMessage { Signal = TestSignals.MainPush() };
        Assert.False((await queue.PublishAsync(message with { RoutingTarget = "other" }, default)).Published);
        Assert.True((await queue.PublishAsync(message, default)).Published);
        Assert.Empty(await other.ReceiveAsync(1));

        var lease = Assert.Single(await queue.ReceiveAsync(1));
        await lease.DeadLetterAsync("poison", "handler kept failing", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => lease.CompleteAsync(default).AsTask());
        Assert.Empty(await queue.ReceiveAsync(1));

        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT reason, dequeue_count FROM queue_dead_letters WHERE id = $id";
        command.Parameters.AddWithValue("$id", lease.MessageId);
        await using var row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(("poison", 1L), (row.GetString(0), row.GetInt64(1)));
    });

    [Fact]
    public Task SettlingAfterAnotherConsumerReceivedTheMessageFails() => TestSqlite.WithDatabaseAsync(async path =>
    {
        var clock = new TestClock();
        var queue = new SqliteSignalQueue(new SqliteDatabase(path), "signals", clock, TimeSpan.FromMinutes(1));
        var signal = TestSignals.MainPush();
        Assert.True((await queue.PublishAsync(new SignalQueueMessage { Signal = signal }, default)).Published);
        var slow = Assert.Single(await queue.ReceiveAsync(1));
        clock.Now += TimeSpan.FromMinutes(2);
        await using var fast = Assert.Single(await queue.ReceiveAsync(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => slow.CompleteAsync(default).AsTask());
        await slow.DisposeAsync();
        await fast.CompleteAsync(default);
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Empty(await queue.ReceiveAsync(1));
    });
}
