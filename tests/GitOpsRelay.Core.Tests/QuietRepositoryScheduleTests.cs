using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.State;
using Microsoft.Extensions.Logging.Abstractions;

namespace GitOpsRelay.Core.Tests;

public sealed class QuietRepositoryScheduleTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private const int RoundsPerDay = 144;
    private readonly ManualClock _clock = new();
    private readonly FakeActivity _activity = new();

    [Fact]
    public async Task QuietRepositoriesAreCheckedOnceADayAndBusyOnesEveryRound()
    {
        var quiet = Quiet(50);
        var busy = Repository("example.org/team/busy");
        _activity.LastChanged[busy.Id] = _clock.Now - TimeSpan.FromDays(3);
        var scheduler = Scheduler([.. quiet, busy]);

        await RunRoundsAsync(scheduler, Day);

        Assert.Equal(RoundsPerDay, busy.Polls);
        Assert.All(quiet, repository => Assert.Equal(1, repository.Polls));
    }

    [Fact]
    public async Task ARepositoryIsCheckedEveryRoundFromItsLastChangeUntilTheBusyWindowPasses()
    {
        var repository = Repository("example.org/team/app");
        _activity.LastChanged[repository.Id] = _clock.Now - TimeSpan.FromDays(30);
        var scheduler = Scheduler([repository], busyWindow: TimeSpan.FromDays(2));

        await RunRoundsAsync(scheduler, Day);
        Assert.Equal(1, repository.Polls);

        // The last round found a change.
        _activity.LastChanged[repository.Id] = _clock.Now;
        await RunRoundsAsync(scheduler, TimeSpan.FromDays(2));
        Assert.Equal(1 + 2 * RoundsPerDay, repository.Polls);

        await RunRoundsAsync(scheduler, Day);
        Assert.Equal(2 + 2 * RoundsPerDay, repository.Polls);
    }

    [Fact]
    public async Task ARepositoryNotCheckedSinceItsSlotIsCheckedInTheNextRound()
    {
        // One was never checked on schedule; the other's slot passed while the relay was stopped.
        var never = Repository("example.org/team/never");
        _activity.LastChecked.Remove(never.Id);
        var stale = Repository("example.org/team/stale");
        _activity.LastChecked[stale.Id] = _clock.Now - TimeSpan.FromDays(3);
        var scheduler = Scheduler([never, stale]);

        await RunRoundsAsync(scheduler, Interval);
        Assert.Equal((1, 1), (never.Polls, stale.Polls));

        await RunRoundsAsync(scheduler, Day);
        Assert.Equal((2, 2), (never.Polls, stale.Polls));
    }

    [Fact]
    public async Task HourlyRunsCheckQuietRepositoriesOnceADayEvenWhenARunIsSkipped()
    {
        var quiet = Quiet(50);

        // Like --poll-once on an hourly schedule: each run is a new process. The fifth run didn't happen.
        for (var hour = 1; hour <= 24; hour++)
        {
            _clock.Now += TimeSpan.FromHours(1);
            if (hour != 5) await Scheduler(quiet).RunRoundAsync(default);
        }

        Assert.All(quiet, repository => Assert.Equal(1, repository.Polls));
    }

    [Fact]
    public async Task AFailedCheckIsRetriedNextRoundEvenByANewProcess()
    {
        var flaky = Repository("example.org/team/flaky", failures: 1);

        PollRoundResult round;
        do
        {
            _clock.Now += Interval;
            round = await Scheduler([flaky]).RunRoundAsync(default);
        } while (flaky.Polls == 0);
        Assert.Single(round.Failures);

        await RunRoundsAsync(Scheduler([flaky]), Interval);
        Assert.Equal(2, flaky.Polls);

        await RunRoundsAsync(Scheduler([flaky]), TimeSpan.FromHours(1));
        Assert.Equal(2, flaky.Polls);
    }

    [Fact]
    public async Task ARepositorySkippedWhileAnotherInstancePollsItStaysDue()
    {
        // Another relay instance holds the lease when this one gets to it. That poll may fail, so this one doesn't
        // record a check it didn't make.
        var shared = Repository("example.org/team/shared", skips: 1);
        _activity.LastChecked.Remove(shared.Id);
        var scheduler = Scheduler([shared]);

        await RunRoundsAsync(scheduler, Interval);
        Assert.Equal(0, shared.Polls);
        await RunRoundsAsync(scheduler, Interval);
        Assert.Equal(1, shared.Polls);

        await RunRoundsAsync(scheduler, Day);
        Assert.Equal(2, shared.Polls);
    }

    private TestRepository Repository(string id, int failures = 0, int skips = 0)
    {
        _activity.LastChecked[id] = _clock.Now;
        return new TestRepository(id, failures, skips);
    }

    private TestRepository[] Quiet(int count) =>
        [.. Enumerable.Range(0, count).Select(i => Repository($"example.org/team/quiet{i}"))];

    private PollScheduler Scheduler(TestRepository[] repositories, TimeSpan? busyWindow = null) =>
        new([.. repositories.Select(repository => new ScheduledRepository(repository.Id, repository))], 4,
            NullLogger<PollScheduler>.Instance,
            new QuietRepositorySchedule(_activity, Day, busyWindow ?? TimeSpan.FromDays(7), _clock));

    private async Task RunRoundsAsync(PollScheduler scheduler, TimeSpan duration)
    {
        for (var elapsed = Interval; elapsed <= duration; elapsed += Interval)
        {
            _clock.Now += Interval;
            await scheduler.RunRoundAsync(default);
        }
    }

    private sealed class TestRepository(string id, int failures, int skips) : ISkippablePollCycle
    {
        private int _failuresLeft = failures;
        private int _skipsLeft = skips;

        public string Id => id;
        public int Polls { get; private set; }

        public async ValueTask RunOnceAsync(CancellationToken cancellationToken) =>
            await TryRunOnceAsync(cancellationToken);

        public ValueTask<bool> TryRunOnceAsync(CancellationToken cancellationToken)
        {
            if (_skipsLeft > 0)
            {
                _skipsLeft--;
                return ValueTask.FromResult(false);
            }
            Polls++;
            if (_failuresLeft > 0)
            {
                _failuresLeft--;
                throw new IOException("Remote unavailable.");
            }
            return ValueTask.FromResult(true);
        }
    }

    private sealed class FakeActivity : IRepositoryActivity
    {
        private readonly Lock _gate = new();

        public Dictionary<string, DateTimeOffset> LastChecked { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> LastChanged { get; } = new(StringComparer.Ordinal);

        public ValueTask<RepositoryActivity> ReadAsync(DateTimeOffset changedSince, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return ValueTask.FromResult(new RepositoryActivity(
                    new Dictionary<string, DateTimeOffset>(LastChecked, StringComparer.Ordinal),
                    LastChanged.Where(change => change.Value >= changedSince).Select(change => change.Key)
                        .ToHashSet(StringComparer.Ordinal)));
            }
        }

        public ValueTask MarkCheckedAsync(string repositoryId, DateTimeOffset checkedAt, CancellationToken cancellationToken)
        {
            lock (_gate) LastChecked[repositoryId] = checkedAt;
            return ValueTask.CompletedTask;
        }
    }
}
