using System.Diagnostics;
using System.Text.Json;
using GitOpsRelay.Contracts;

namespace GitOpsRelay.Core.Queues;

/// <summary>Behavior every queue provider shares, so each provider only talks to its broker.</summary>
public static class SignalQueueProviders
{
    /// <summary>The most messages one receive call may return.</summary>
    public const int MaxReceiveBatch = 32;

    private static readonly TimeSpan PollDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>The body every provider sends: the signal's CloudEvents JSON.</summary>
    public static byte[] ToJsonBytes(this SignalQueueMessage message) =>
        JsonSerializer.SerializeToUtf8Bytes(message.Signal, GitSignalJsonContext.Default.GitSignal);

    /// <summary>The result for a message routed to a different queue than the publisher writes to.</summary>
    public static SignalPublishResult? RejectIfRoutedElsewhere(this SignalQueueMessage message, string queueName) =>
        message.RoutingTarget is null || message.RoutingTarget == queueName
            ? null
            : new(false, Error: "Routing target does not match the configured queue.");

    /// <summary>Publishes messages one at a time, for brokers without a batch send.</summary>
    public static async ValueTask<IReadOnlyList<SignalPublishResult>> PublishEachAsync(this ISignalQueuePublisher publisher,
        IReadOnlyCollection<SignalQueueMessage> messages, CancellationToken cancellationToken)
    {
        var results = new List<SignalPublishResult>(messages.Count);
        foreach (var message in messages)
            results.Add(await publisher.PublishAsync(message, cancellationToken).ConfigureAwait(false));
        return results;
    }

    /// <summary>
    /// Validates receive arguments, then calls <paramref name="tryReceive"/> until it returns messages or
    /// <paramref name="maxWaitTime"/> passes, checking every 250 ms. A zero wait checks once.
    /// </summary>
    public static async ValueTask<IReadOnlyList<T>> ReceiveWithWaitAsync<T>(int maximumMessages, TimeSpan? maxWaitTime,
        Func<CancellationToken, Task<IReadOnlyList<T>>> tryReceive, CancellationToken cancellationToken)
    {
        if (maximumMessages is < 1 or > MaxReceiveBatch) throw new ArgumentOutOfRangeException(nameof(maximumMessages));
        var wait = maxWaitTime ?? TimeSpan.Zero;
        if (wait < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxWaitTime));
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var messages = await tryReceive(cancellationToken).ConfigureAwait(false);
            if (messages.Count != 0) return messages;
            var remaining = wait - Stopwatch.GetElapsedTime(start);
            if (remaining <= TimeSpan.Zero) return messages;
            await Task.Delay(remaining < PollDelay ? remaining : PollDelay, cancellationToken).ConfigureAwait(false);
        }
    }
}
