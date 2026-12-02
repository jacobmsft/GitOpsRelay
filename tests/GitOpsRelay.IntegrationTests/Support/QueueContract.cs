using GitOpsRelay.Core.Queues;

namespace GitOpsRelay.IntegrationTests;

/// <summary>
/// Delivery behavior every queue provider must have. The consumer must use a one-second lease so
/// the check can wait out an expired lease. Passing a publisher and consumer built separately over
/// the same queue also checks that a message survives between independent clients.
/// </summary>
internal static class QueueContract
{
    private static readonly TimeSpan LeaseExpiry = TimeSpan.FromSeconds(1.5);

    public static async Task DeliversUntilCompletedAsync(ISignalQueuePublisher publisher, ISignalQueueConsumer consumer)
    {
        var signal = TestSignals.MainPush();
        var sent = await publisher.PublishAsync(new SignalQueueMessage { Signal = signal }, default);
        Assert.True(sent.Published, sent.Error);

        await using (var first = Assert.Single(await consumer.ReceiveAsync(1)))
        {
            Assert.Equal(sent.MessageId, first.MessageId);
            Assert.Equal(1, first.DeliveryCount);
            Assert.Equal(signal.Id, first.Deserialize().Id);
            Assert.Empty(await consumer.ReceiveAsync(1));
            await first.AbandonAsync(TimeSpan.Zero, default);
        }
        await using (var second = Assert.Single(await consumer.ReceiveAsync(1)))
        {
            Assert.Equal(2, second.DeliveryCount);
            // Disposing without settling must release the message.
        }

        // A worker that crashes never settles; the message comes back once its lease expires.
        var crashed = Assert.Single(await consumer.ReceiveAsync(1));
        Assert.Equal(3, crashed.DeliveryCount);
        await Task.Delay(LeaseExpiry);
        await using var last = Assert.Single(await consumer.ReceiveAsync(1));
        Assert.Equal(4, last.DeliveryCount);
        Assert.NotNull(await last.RenewLockAsync(default));
        Assert.Equal(TestData.Sha1Next, last.Deserialize().Data.Change!.AfterSha);
        await last.CompleteAsync(default);

        // Completed means deleted, not merely hidden.
        await Task.Delay(LeaseExpiry);
        Assert.Empty(await consumer.ReceiveAsync(1));
    }
}
