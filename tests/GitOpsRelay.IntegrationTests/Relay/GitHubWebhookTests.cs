using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using GitOpsRelay.Contracts;

namespace GitOpsRelay.IntegrationTests;

/// <summary>Signed GitHub deliveries through the real relay host into the queue.</summary>
public sealed class GitHubWebhookTests
{
    private static readonly string Zero = new('0', 40);

    [AzuriteFact]
    public async Task OnlyVerifiedPushForAConfiguredRepoReachesWorker()
    {
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var repo = TestData.Repository();
        await using var relay = await TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://example.org/team/other.git",
            ["GITOPSRELAY_REPOSITORIES:1:Url"] = repo.CloneUrl,
            ["GITOPSRELAY_WEBHOOK_SECRET"] = secret
        });
        var delivery = Guid.NewGuid().ToString();
        Task<HttpStatusCode> Send(string cloneUrl, string signingSecret) => relay.SendGitHubAsync("push",
            new { repository = new { clone_url = cloneUrl }, @ref = "refs/heads/main", before = TestData.Sha1, after = TestData.Sha1Next },
            signingSecret, delivery);

        Assert.Equal(HttpStatusCode.Unauthorized, await Send(repo.CloneUrl, secret + "!"));
        Assert.Equal(HttpStatusCode.Forbidden, await Send("https://github.com/unregistered/repo.git", secret));
        Assert.Empty((await relay.Queue.PeekMessagesAsync()).Value);
        Assert.Equal(HttpStatusCode.NoContent, await Send(repo.CloneUrl, secret));
        Assert.Equal(HttpStatusCode.NoContent, await Send(repo.CloneUrl, secret));

        var worker = await TestProcess.RunEchoWorkerOnceAsync(relay.Queue.Name);
        Assert.True(worker.Code == 0, worker.Error);
        var signal = JsonSerializer.Deserialize(worker.Output, GitSignalJsonContext.Default.GitSignal)!;
        Assert.Equal("github.com/octo/app", signal.Data.Repository.CanonicalId);
        Assert.Equal("webhook", signal.Data.Ingestion.Mode);
        Assert.Equal(delivery, signal.Data.Ingestion.RawDeliveryId);
        Assert.Equal(TestData.Sha1, signal.Data.Change!.BeforeSha);
        Assert.Equal(TestData.Sha1Next, signal.Data.Change.AfterSha);
        Assert.Equal(0, (await relay.Queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);
    }

    [AzuriteFact]
    public async Task DefaultBranchTrackingReportsOnlyPushesToTheDefaultBranch()
    {
        using var git = await TestGitRepository.CreateAsync();
        var a = await git.CommitAsync("A");
        await git.GitAsync("branch", "feature");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string url = "https://example.org/team/default.git";
        await using var relay = await TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = url,
            ["GITOPSRELAY_REPOSITORIES:0:Remote"] = git.Location,
            ["GITOPSRELAY_WEBHOOK_SECRET"] = secret,
            ["GITOPSRELAY_TRACKED_REFS"] = "default-branch"
        });
        var repository = new { clone_url = url, default_branch = "main" };
        Task<HttpStatusCode> Send(object repo, string refName) =>
            relay.SendGitHubAsync("push", new { repository = repo, @ref = refName, before = Zero, after = a }, secret);
        const HttpStatusCode ok = HttpStatusCode.NoContent;

        Assert.Equal(ok, await Send(repository, "refs/heads/feature"));
        Assert.Equal(ok, await Send(repository, "refs/tags/v1"));
        // Without default_branch in the payload, the relay asks Git, which names main.
        Assert.Equal(ok, await Send(new { clone_url = url }, "refs/heads/feature"));
        Assert.Empty((await relay.Queue.PeekMessagesAsync()).Value);

        Assert.Equal(ok, await Send(repository, "refs/heads/main"));
        var signals = await relay.ReceiveSignalsAsync();
        Assert.Equal([GitSignalTypes.BranchCreated, GitSignalTypes.Push], signals.Select(s => s.Type).Order());
        Assert.All(signals, s => Assert.Equal(("refs/heads/main", a), (s.Data.Change!.Ref, s.Data.Change.AfterSha!)));
        Assert.All(signals, s => Assert.Equal("refs/heads/main", s.Data.Repository.DefaultBranch));
    }

    [AzuriteFact]
    public async Task CreateDeleteAndPullRequestEventsPublishEachChangeOnce()
    {
        using var git = await TestGitRepository.CreateAsync();
        var a = await git.CommitAsync("A");
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        const string url = "https://example.org/team/events.git";
        await using var relay = await TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = url,
            ["GITOPSRELAY_REPOSITORIES:0:Remote"] = git.Location,
            ["GITOPSRELAY_WEBHOOK_SECRET"] = secret
        });
        var repository = new { clone_url = url };
        Task<HttpStatusCode> Send(string kind, object payload) => relay.SendGitHubAsync(kind, payload, secret);
        const HttpStatusCode ok = HttpStatusCode.NoContent;

        // GitHub reports a new branch twice: a push from "nothing" and a create event. Publish it once.
        Assert.Equal(ok, await Send("push", new { repository, @ref = "refs/heads/main", before = Zero, after = a }));
        Assert.Equal(ok, await Send("create", new { repository, @ref = "main", ref_type = "branch" }));
        var created = await relay.ReceiveSignalsAsync();
        Assert.Equal([GitSignalTypes.BranchCreated, GitSignalTypes.Push], created.Select(s => s.Type).Order());
        Assert.All(created, s => Assert.Equal(a, s.Data.Change!.AfterSha));

        // A create event on its own carries no commit, so the relay reads it from Git.
        await git.GitAsync("branch", "feature");
        Assert.Equal(ok, await Send("create", new { repository, @ref = "feature", ref_type = "branch" }));
        var feature = await relay.ReceiveSignalsAsync();
        Assert.Equal([GitSignalTypes.BranchCreated, GitSignalTypes.Push], feature.Select(s => s.Type).Order());
        Assert.All(feature, s => Assert.Equal(("refs/heads/feature", a), (s.Data.Change!.Ref, s.Data.Change.AfterSha!)));

        // A delete event followed by the matching push delivery: one deleted signal.
        await git.GitAsync("branch", "-D", "feature");
        Assert.Equal(ok, await Send("delete", new { repository, @ref = "feature", ref_type = "branch" }));
        Assert.Equal(ok, await Send("push", new { repository, @ref = "refs/heads/feature", before = a, after = Zero }));
        var deleted = Assert.Single(await relay.ReceiveSignalsAsync());
        Assert.Equal(GitSignalTypes.BranchDeleted, deleted.Type);
        Assert.Equal(a, deleted.Data.Change!.BeforeSha);
        Assert.Null(deleted.Data.Change.AfterSha);

        // Pull requests: a redelivery (same delivery ID) is published once, labels are ignored, a
        // close-then-reopen is reported even though the reopened state matches the original open.
        object Pr(string action, string state, bool merged, string? mergeSha) => new
        {
            action,
            repository,
            pull_request = new
            {
                id = 1001, number = 7, title = "Add login", state, draft = false, merged, merge_commit_sha = mergeSha,
                head = new { @ref = "feature", sha = a }, @base = new { @ref = "main", sha = a }
            }
        };
        var opened = Guid.NewGuid().ToString();
        Assert.Equal(ok, await relay.SendGitHubAsync("pull_request", Pr("opened", "open", false, TestData.Sha1), secret, opened));
        Assert.Equal(ok, await relay.SendGitHubAsync("pull_request", Pr("opened", "open", false, TestData.Sha1), secret, opened));
        Assert.Equal(ok, await Send("pull_request", Pr("labeled", "open", false, null)));
        Assert.Equal(ok, await Send("pull_request", Pr("closed", "closed", false, null)));
        Assert.Equal(ok, await Send("pull_request", Pr("reopened", "open", false, TestData.Sha1Next)));
        Assert.Equal(ok, await Send("pull_request", Pr("closed", "closed", true, TestData.Sha1Next)));
        var prs = (await relay.ReceiveSignalsAsync()).GroupBy(s => s.Type).ToDictionary(g => g.Key, g => g.ToList());
        Assert.Equal(2, prs[GitSignalTypes.PullRequestOpened].Count);
        Assert.Single(prs[GitSignalTypes.PullRequestClosed]);
        Assert.All(prs[GitSignalTypes.PullRequestOpened], s => Assert.Null(s.Data.PullRequest!.MergeCommitSha));
        var merge = Assert.Single(prs[GitSignalTypes.PullRequestMerged]);
        Assert.Equal(("pr/7", "refs/heads/main"), (merge.Subject, merge.Targetref!));
        Assert.Equal(TestData.Sha1Next, merge.Data.PullRequest!.MergeCommitSha);

        Assert.Equal(HttpStatusCode.BadRequest, await Send("issues", new { repository }));
    }
}
