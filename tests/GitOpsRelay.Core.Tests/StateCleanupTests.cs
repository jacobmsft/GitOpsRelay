using GitOpsRelay.Contracts;
using GitOpsRelay.Core.State;
using Microsoft.Extensions.Logging.Abstractions;

namespace GitOpsRelay.Core.Tests;

public sealed class StateCleanupTests
{
    private static readonly CanonicalRepositoryId Repo = CanonicalRepositoryId.FromRemote("https://github.com/Octo/App.git");
    private static readonly CanonicalRepositoryId Other = CanonicalRepositoryId.FromRemote("https://github.com/Octo/Lib.git");

    [Fact]
    public async Task CleanupMarksPolledRepositoriesBeforeDeletingUnpolledOnes()
    {
        var clock = new ManualClock();
        var cleanup = new RecordingCleanup();

        await new StateCleanupService(cleanup, [Repo, Other], clock, TimeSpan.FromDays(7),
            NullLogger<StateCleanupService>.Instance).RunOnceAsync(default);

        // Marking first means a relay that was stopped longer than the retention keeps its own repositories.
        Assert.Equal(["mark " + Repo.Value, "mark " + Other.Value, "clean"], cleanup.Calls);
        Assert.Equal([new StateCleanupPolicy(clock.Now, clock.Now.AddDays(-1), clock.Now.AddDays(-7))], cleanup.Policies);
    }

    [Fact]
    public async Task CleanupWithoutRetentionKeepsEveryRepository()
    {
        var clock = new ManualClock();
        var cleanup = new RecordingCleanup();

        await new StateCleanupService(cleanup, [], clock, null, NullLogger<StateCleanupService>.Instance)
            .RunOnceAsync(default);

        Assert.Equal([new StateCleanupPolicy(clock.Now, clock.Now.AddDays(-1), null)], cleanup.Policies);
    }

    [Fact]
    public async Task FailedMarkDeletesNothing()
    {
        var cleanup = new RecordingCleanup { FailMarks = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => new StateCleanupService(cleanup, [Repo],
            new ManualClock(), TimeSpan.FromDays(7), NullLogger<StateCleanupService>.Instance).RunOnceAsync(default).AsTask());

        Assert.Empty(cleanup.Policies);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RecordingCleanup : IStateCleanup
    {
        public bool FailMarks { get; init; }
        public List<string> Calls { get; } = [];
        public List<StateCleanupPolicy> Policies { get; } = [];

        public ValueTask MarkPolledAsync(CanonicalRepositoryId repositoryId, CancellationToken cancellationToken)
        {
            if (FailMarks) throw new InvalidOperationException("Storage unavailable.");
            Calls.Add("mark " + repositoryId.Value);
            return ValueTask.CompletedTask;
        }

        public ValueTask<StateCleanupResult> CleanUpAsync(StateCleanupPolicy policy, CancellationToken cancellationToken)
        {
            Calls.Add("clean");
            Policies.Add(policy);
            return ValueTask.FromResult(StateCleanupResult.None);
        }
    }
}
