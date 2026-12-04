using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Core.State;
using GitOpsRelay.Polling.Git;

namespace GitOpsRelay.Core.Tests;

public sealed class GitPollCycleTests
{
    private const string Main = "refs/heads/main";
    private const string Feature = "refs/heads/feature";
    private const string Tag = "refs/tags/v1";
    private readonly Reader _reader = new();
    private readonly Publisher _queue = new();
    private readonly RefSnapshotStoreContractTests.TestRefSnapshotStore _store = new();
    private readonly DeduplicationContractTests.TestDeduplicator _dedup = new();
    private readonly CanonicalRepositoryId _id = CanonicalRepositoryId.FromRemote(TestData.Repository().CloneUrl);

    private GitPollCycle Cycle(IDistributedPollLeaseProvider? leases = null, TrackedRefs tracked = TrackedRefs.All) => new(
        "local-repo", TestData.Repository(), _reader, _store,
        new RefSnapshotDiffEngine(new GitSignalNormalizer()),
        new RefTransitionWriter(_store, _dedup, _queue, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30)),
        TimeProvider.System, leases, trackedRefs: tracked);

    [Fact]
    public async Task SkipsTheRepoWhileAnotherInstanceHoldsItsLeaseAndStopsIfTheLeaseIsLost()
    {
        _reader.Refs[Main] = TestData.Sha1;
        var leases = new Leases { Held = true };
        Assert.False(await Cycle(leases).TryRunOnceAsync(default));
        Assert.Equal(0, _reader.Reads);
        Assert.False(await _store.IsBaselineSeededAsync(_id));

        leases.Held = false;
        leases.Lost = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cycle(leases).RunOnceAsync(default).AsTask());
        Assert.False(await _store.IsBaselineSeededAsync(_id));

        leases.Lost = false;
        Assert.True(await Cycle(leases).TryRunOnceAsync(default));
        Assert.True(await _store.IsBaselineSeededAsync(_id));
        Assert.Equal(2, leases.Released);
    }

    [Fact]
    public async Task SilentBaselineThenUpdateAdvancesOnlyAfterPublish()
    {
        _reader.Refs[Main] = TestData.Sha1;
        await Cycle().RunOnceAsync(default);
        Assert.Empty(_queue.Accepted);
        _reader.Refs[Main] = TestData.Sha1Next;
        _queue.RejectType = GitSignalTypes.Push;
        await Assert.ThrowsAsync<IOException>(() => Cycle().RunOnceAsync(default).AsTask());
        Assert.Equal(TestData.Sha1, (await _store.ReadRefAsync(_id, Main))!.ObjectId);
        _queue.RejectType = null;
        await Cycle().RunOnceAsync(default);
        await Cycle().RunOnceAsync(default);
        var signal = Assert.Single(_queue.Accepted);
        Assert.Equal(GitSignalTypes.Push, signal.Type);
        Assert.Equal(Main, signal.Data.Change!.Ref);
        Assert.Equal(Main, signal.Data.Repository.DefaultBranch);
        Assert.Equal(TestData.Sha1, signal.Data.Change.BeforeSha);
        Assert.Equal(TestData.Sha1Next, signal.Data.Change.AfterSha);
        Assert.Equal(TestData.Sha1Next, (await _store.ReadRefAsync(_id, Main))!.ObjectId);
    }

    [Fact]
    public async Task FailedSecondCreateSignalRetriesWithoutRepublishingFirstAndCanRecreateDeletedRef()
    {
        await Cycle().RunOnceAsync(default);
        _reader.Refs[Main] = TestData.Sha1;
        _queue.RejectType = GitSignalTypes.Push;
        await Assert.ThrowsAsync<IOException>(() => Cycle().RunOnceAsync(default).AsTask());
        Assert.Null(await _store.ReadRefAsync(_id, Main));
        _queue.RejectType = null;
        await Cycle().RunOnceAsync(default);
        _reader.Refs.Clear();
        await Cycle().RunOnceAsync(default);
        _reader.Refs[Main] = TestData.Sha1Next;
        await Cycle().RunOnceAsync(default);
        Assert.Equal([GitSignalTypes.BranchCreated, GitSignalTypes.Push, GitSignalTypes.BranchDeleted,
            GitSignalTypes.BranchCreated, GitSignalTypes.Push], _queue.Accepted.Select(s => s.Type));
        Assert.Equal(TestData.Sha1Next, (await _store.ReadRefAsync(_id, Main))!.ObjectId);
    }

    [Fact]
    public async Task RollbackAndRollForwardCanRepeatTheSameTransition()
    {
        foreach (var sha in new[] { TestData.Sha1, TestData.Sha1Next, TestData.Sha1, TestData.Sha1Next })
        {
            _reader.Refs[Main] = sha;
            await Cycle().RunOnceAsync(default);
        }
        Assert.Equal(3, _queue.Accepted.Count);
        Assert.Equal(_queue.Accepted[0].Idempotencykey, _queue.Accepted[2].Idempotencykey);
        Assert.NotEqual(_queue.Accepted[0].Id, _queue.Accepted[2].Id);
    }

    [Fact]
    public async Task ReconcileDoesNotRollBackStateThatAdvancedDuringItsGitRead()
    {
        _reader.Refs[Main] = TestData.Sha1;
        await Cycle().RunOnceAsync(default);
        var saved = await _store.ReadRefAsync(_id, Main);

        // A create delivery's Git read still sees A while a concurrent push delivery saves B.
        _reader.OnRead = async () =>
            Assert.True((await _store.TryCompareAndSwapRefAsync(_id, Main, saved!.Version, TestData.Sha1Next)).Saved);
        await Cycle().ReconcileRefAsync(Main, TestData.Ingestion("webhook"), default);

        Assert.Empty(_queue.Accepted);
        Assert.Equal(TestData.Sha1Next, (await _store.ReadRefAsync(_id, Main))!.ObjectId);
    }

    [Fact]
    public async Task FailedGitReadDoesNotDeleteSavedRefs()
    {
        _reader.Refs[Main] = TestData.Sha1;
        await Cycle().RunOnceAsync(default);
        _reader.Fail = true;
        await Assert.ThrowsAsync<IOException>(() => Cycle().RunOnceAsync(default).AsTask());
        Assert.Empty(_queue.Accepted);
        Assert.Equal(TestData.Sha1, (await _store.ReadRefAsync(_id, Main))!.ObjectId);
    }

    [Fact]
    public async Task DefaultBranchTrackingSavesAndReportsOnlyTheDefaultBranch()
    {
        _reader.Refs[Main] = TestData.Sha1;
        _reader.Refs[Feature] = TestData.Sha1;
        _reader.Refs[Tag] = TestData.Sha1;
        await Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default);
        Assert.Null(await _store.ReadRefAsync(_id, Feature));
        Assert.Null(await _store.ReadRefAsync(_id, Tag));

        // Other branches and tags change without a signal, from polling or from a webhook's re-read.
        _reader.Refs[Feature] = TestData.Sha1Next;
        _reader.Refs.Remove(Tag);
        await Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default);
        await Cycle(tracked: TrackedRefs.DefaultBranch).ReconcileRefAsync(Feature, TestData.Ingestion("webhook"), default);
        Assert.Empty(_queue.Accepted);

        _reader.Refs[Main] = TestData.Sha1Next;
        await Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default);
        var push = Assert.Single(_queue.Accepted);
        Assert.Equal((GitSignalTypes.Push, Main), (push.Type, push.Data.Change!.Ref));
        Assert.Equal((TestData.Sha1, TestData.Sha1Next), (push.Data.Change.BeforeSha, push.Data.Change.AfterSha));
    }

    [Fact]
    public async Task NarrowingToTheDefaultBranchOrRenamingItReportsNoDeletions()
    {
        const string Trunk = "refs/heads/trunk";
        _reader.Refs[Main] = TestData.Sha1;
        _reader.Refs[Feature] = TestData.Sha1;
        await Cycle().RunOnceAsync(default);
        await Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default);
        Assert.Empty(_queue.Accepted);

        // main is renamed to trunk and moves: trunk is new to the relay, and main isn't reported deleted.
        _reader.Refs.Remove(Main);
        _reader.Refs[Trunk] = TestData.Sha1Next;
        _reader.DefaultBranch = Trunk;
        await Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default);
        Assert.Equal([GitSignalTypes.BranchCreated, GitSignalTypes.Push], _queue.Accepted.Select(s => s.Type));
        Assert.All(_queue.Accepted, signal => Assert.Equal(Trunk, signal.Data.Change!.Ref));
    }

    [Fact]
    public async Task UnknownDefaultBranchFailsInsteadOfGuessingButAnEmptyRepoIsFine()
    {
        _reader.DefaultBranch = null;
        await Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default);
        Assert.True(await _store.IsBaselineSeededAsync(_id));

        _reader.Refs[Main] = TestData.Sha1;
        await Assert.ThrowsAsync<InvalidDataException>(() => Cycle(tracked: TrackedRefs.DefaultBranch).RunOnceAsync(default).AsTask());
        Assert.Empty(_queue.Accepted);
        Assert.Null(await _store.ReadRefAsync(_id, Main));
    }

    private sealed class Reader : IGitRefReader
    {
        public Dictionary<string, string> Refs { get; } = [];
        public string? DefaultBranch { get; set; } = Main;
        public bool Fail { get; set; }
        public int Reads { get; private set; }
        /// <summary>Runs once during the next read, to simulate another delivery changing state meanwhile.</summary>
        public Func<Task>? OnRead { get; set; }

        public async Task<GitRemoteRefs> ReadAsync(string repository, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            if (OnRead is { } concurrent)
            {
                OnRead = null;
                await concurrent();
            }
            return Fail ? throw new IOException("git unavailable") : new(new Dictionary<string, string>(Refs), DefaultBranch);
        }
    }

    private sealed class Leases : IDistributedPollLeaseProvider
    {
        public bool Held { get; set; }
        public bool Lost { get; set; }
        public int Released { get; private set; }

        public ValueTask<IDistributedPollLease?> TryAcquireAsync(string canonicalRepositoryId, TimeSpan duration,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult<IDistributedPollLease?>(Held ? null : new Lease(this, new CancellationToken(Lost)));

        private sealed class Lease(Leases owner, CancellationToken lost) : IDistributedPollLease
        {
            public CancellationToken LeaseLostToken => lost;
            public ValueTask<bool> RenewAsync(TimeSpan duration, CancellationToken cancellationToken) => ValueTask.FromResult(true);
            public ValueTask DisposeAsync()
            {
                owner.Released++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class Publisher : ISignalQueuePublisher
    {
        public List<GitSignal> Accepted { get; } = [];
        public string? RejectType { get; set; }
        public SignalQueueCapabilities Capabilities => SignalQueueCapabilities.None;
        public ValueTask<SignalPublishResult> PublishAsync(SignalQueueMessage message, CancellationToken cancellationToken)
        {
            var accepted = message.Signal.Type != RejectType;
            if (accepted) Accepted.Add(message.Signal);
            return ValueTask.FromResult(new SignalPublishResult(accepted));
        }
        public ValueTask<IReadOnlyList<SignalPublishResult>> PublishBatchAsync(IReadOnlyCollection<SignalQueueMessage> messages,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
