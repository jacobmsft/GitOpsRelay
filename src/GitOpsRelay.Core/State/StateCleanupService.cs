using GitOpsRelay.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GitOpsRelay.Core.State;

/// <summary>
/// Runs <see cref="IStateCleanup"/> when the relay starts and then every hour. A failed run is logged and tried
/// again at the next interval, so cleanup never stops polling or webhooks.
/// </summary>
/// <param name="polledRepositories">
/// The repositories this relay polls. Each run first records that they are still polled, so no relay's
/// cleanup removes them, even after this relay was stopped for longer than the retention period.
/// </param>
/// <param name="repositoryRetention">
/// How long a repository may go unpolled before its state is deleted. Null keeps every repository, which a relay
/// that doesn't poll must use, because nothing would record that its repositories are still watched.
/// </param>
public sealed class StateCleanupService(IStateCleanup cleanup, IReadOnlyCollection<CanonicalRepositoryId> polledRepositories,
    TimeProvider clock, TimeSpan? repositoryRetention, ILogger<StateCleanupService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    // Deleted-ref markers only matter within the dedup window (minutes); a day leaves a wide margin.
    private static readonly TimeSpan DeletedRefRetention = TimeSpan.FromDays(1);

    public async ValueTask<StateCleanupResult> RunOnceAsync(CancellationToken cancellationToken)
    {
        // If a mark fails, nothing is deleted this run.
        foreach (var repository in polledRepositories)
            await cleanup.MarkPolledAsync(repository, cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var result = await cleanup.CleanUpAsync(
            new StateCleanupPolicy(now, now - DeletedRefRetention, now - repositoryRetention), cancellationToken)
            .ConfigureAwait(false);
        if (result != StateCleanupResult.None)
        {
            logger.LogInformation(
                "Cleanup removed {ExpiredRecords} expired records, {DeletedRefs} deleted-ref markers and {Repositories} repositories no relay polls.",
                result.ExpiredRecords, result.DeletedRefs, result.Repositories);
        }
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "GitOpsRelay state cleanup failed; retrying at the next interval.");
            }
            await Task.Delay(Interval, clock, stoppingToken).ConfigureAwait(false);
        }
    }
}
