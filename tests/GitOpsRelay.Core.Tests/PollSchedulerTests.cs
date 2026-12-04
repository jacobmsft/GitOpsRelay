using GitOpsRelay.Core.Polling;
using Microsoft.Extensions.Logging.Abstractions;

namespace GitOpsRelay.Core.Tests;

public sealed class PollSchedulerTests
{
    [Fact]
    public async Task PollsEveryRepositorySeveralAtATimeButNoMoreThanTheLimit()
    {
        var probe = new ConcurrencyProbe();
        var repositories = Enumerable.Range(0, 20)
            .Select(i => new ScheduledRepository($"example.org/team/repo{i}", new Cycle(probe.RunAsync))).ToArray();

        var round = await Scheduler(repositories, maxParallelism: 4).RunRoundAsync(default);

        Assert.Equal((20, 20), (round.Total, round.Polled));
        Assert.Empty(round.Failures);
        Assert.Equal(20, probe.Runs);
        Assert.InRange(probe.MostAtOnce, 2, 4);
    }

    [Fact]
    public async Task AFailingRepositoryIsReportedWithoutFailingTheRound()
    {
        var polled = 0;
        var scheduler = Scheduler(
        [
            new("example.org/team/first", new Cycle(_ => { Interlocked.Increment(ref polled); return ValueTask.CompletedTask; })),
            new("example.org/team/missing", new Cycle(_ => throw new IOException("git ls-remote failed"))),
            new("example.org/team/second", new Cycle(_ => { Interlocked.Increment(ref polled); return ValueTask.CompletedTask; }))
        ]);

        var round = await scheduler.RunRoundAsync(default);
        Assert.Contains("example.org/team/missing", Assert.Single(round.Failures).Message);
        Assert.Equal(2, polled);

        // The background loop keeps its normal interval: no exception means no failure backoff.
        await scheduler.RunOnceAsync(default);
    }

    [Fact]
    public async Task ARoundFailsOnlyWhenEveryRepositoryFailsAndSomeWerentAlreadyFailing()
    {
        var scheduler = Scheduler(
        [
            new("example.org/team/first", new Cycle(_ => throw new IOException("storage unavailable"))),
            new("example.org/team/second", new Cycle(_ => throw new IOException("storage unavailable")))
        ]);

        var failed = await Assert.ThrowsAsync<AggregateException>(() => scheduler.RunOnceAsync(default).AsTask());
        Assert.Equal(2, failed.InnerExceptions.Count);

        // Repositories that keep failing say nothing new, so the loop goes back to its normal interval.
        await scheduler.RunOnceAsync(default);
    }

    private static PollScheduler Scheduler(ScheduledRepository[] repositories, int maxParallelism = 8) =>
        new(repositories, maxParallelism, NullLogger<PollScheduler>.Instance);

    private sealed class Cycle(Func<CancellationToken, ValueTask> run) : IPollCycle
    {
        public ValueTask RunOnceAsync(CancellationToken cancellationToken) => run(cancellationToken);
    }

    /// <summary>Counts polls and the most that ran at the same time.</summary>
    private sealed class ConcurrencyProbe
    {
        private int _running;
        private int _mostAtOnce;
        private int _runs;

        public int Runs => _runs;
        public int MostAtOnce => _mostAtOnce;

        public async ValueTask RunAsync(CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _running);
            int seen;
            while (now > (seen = _mostAtOnce) && Interlocked.CompareExchange(ref _mostAtOnce, now, seen) != seen) { }
            await Task.Delay(20, cancellationToken);
            Interlocked.Decrement(ref _running);
            Interlocked.Increment(ref _runs);
        }
    }
}
