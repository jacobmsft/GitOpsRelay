using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace GitOpsRelay.Core.Polling;

/// <summary>A repository's poll cycle and the canonical ID its results are reported under.</summary>
public sealed record ScheduledRepository(string RepositoryId, IPollCycle Cycle);

/// <summary>What one round did. Each failure's message names its repository.</summary>
/// <param name="Retried">How many of the polled repositories had failed the round before.</param>
public sealed record PollRoundResult(int Total, int Polled, int Retried, IReadOnlyList<Exception> Failures);

/// <summary>
/// Polls many repositories in rounds, several at a time. Without a <see cref="QuietRepositorySchedule"/> every
/// round polls every repository; with one, only the repositories it says are due. A repository that fails doesn't
/// stop the others or fail the round: its failure is logged and returned. <see cref="RunOnceAsync"/> fails only
/// when every polled repository failed and at least one of them hadn't failed the round before. That points to a
/// new shared problem (storage, network) worth retrying soon, while a repository that keeps failing says nothing
/// new, so permanently broken repositories never shorten the interval to the failure backoff.
/// </summary>
public sealed class PollScheduler(
    IReadOnlyList<ScheduledRepository> repositories,
    int maxParallelism,
    ILogger<PollScheduler> logger,
    QuietRepositorySchedule? schedule = null) : IPollCycle
{
    private volatile IReadOnlySet<string> _failedLastRound = new HashSet<string>();

    public async ValueTask<PollRoundResult> RunRoundAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var failedBefore = _failedLastRound;
        var due = schedule is null ? repositories
            : await schedule.SelectDueAsync(repositories, cancellationToken).ConfigureAwait(false);
        var failures = new ConcurrentQueue<(string RepositoryId, Exception Error)>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallelism, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(due, options, async (repository, token) =>
        {
            try
            {
                await repository.Cycle.RunOnceAsync(token).ConfigureAwait(false);
            }
            catch (Exception exception) when (!token.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Polling {RepositoryId} failed.", repository.RepositoryId);
                failures.Enqueue((repository.RepositoryId,
                    new InvalidOperationException($"Polling {repository.RepositoryId} failed.", exception)));
            }
        }).ConfigureAwait(false);
        _failedLastRound = failures.Select(failure => failure.RepositoryId).ToHashSet(StringComparer.Ordinal);

        var retried = due.Count(repository => failedBefore.Contains(repository.RepositoryId));
        var result = new PollRoundResult(repositories.Count, due.Count, retried,
            [.. failures.Select(failure => failure.Error)]);
        logger.LogInformation("Polled {Polled} of {Total} repositories in {Elapsed}; {Failed} failed.",
            result.Polled, result.Total, Stopwatch.GetElapsedTime(started), result.Failures.Count);
        return result;
    }

    public async ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        var round = await RunRoundAsync(cancellationToken).ConfigureAwait(false);
        if (round.Failures.Count == round.Polled && round.Polled > round.Retried)
            throw new AggregateException("Every polled repository failed.", round.Failures);
    }
}