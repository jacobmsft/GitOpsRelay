using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Queues;
using Microsoft.Extensions.DependencyInjection;

namespace GitOpsRelay.Client;

public sealed class GitSignalClient(ISignalQueueConsumer consumer)
{
    public async ValueTask<bool> ProcessOneAsync(
        Func<GitSignal, ISignalMessageLease, CancellationToken, Task> handle,
        TimeSpan maxWaitTime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        var leases = await consumer.ReceiveAsync(1, maxWaitTime, cancellationToken);
        if (leases.Count == 0) return false;
        await using var lease = leases.Single();
        await handle(lease.Deserialize(), lease, cancellationToken);
        await lease.CompleteAsync(cancellationToken);
        return true;
    }
}

public static class ConsumerServiceCollectionExtensions
{
    public static IServiceCollection AddGitOpsRelayConsumer(this IServiceCollection services,
        Func<IServiceProvider, ISignalQueueConsumer> provider) =>
        services.AddSingleton(provider).AddSingleton<GitSignalClient>();
}
