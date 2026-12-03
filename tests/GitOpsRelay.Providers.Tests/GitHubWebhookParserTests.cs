using System.Text.Json;
using GitOpsRelay.Contracts;
using GitOpsRelay.Providers.GitHub;

namespace GitOpsRelay.Providers.Tests;

public sealed class GitHubWebhookParserTests
{
    private const string Url = "https://github.com/octo/app.git";
    private static readonly object Repository = new { clone_url = Url };

    private static GitHubEvent? Parse(string eventName, object payload) =>
        GitHubWebhookParser.Parse(eventName, JsonSerializer.SerializeToUtf8Bytes(payload));

    [Fact]
    public void PushKeepsBothCommitsClassifiesTheRefAndNamesTheDefaultBranch()
    {
        var push = Assert.IsType<GitHubPushEvent>(Parse("push", new
        {
            repository = new { clone_url = Url, default_branch = "main" },
            @ref = "refs/tags/v1", before = TestData.Sha1, after = TestData.Sha1Next, forced = true
        }));
        Assert.Equal(new GitHubPushEvent(Url, "refs/tags/v1", "tag", TestData.Sha1, TestData.Sha1Next, true, "refs/heads/main"), push);
        Assert.Null(Assert.IsType<GitHubPushEvent>(Parse("push", new
        {
            repository = Repository, @ref = "refs/heads/main", before = TestData.Sha1, after = TestData.Sha1Next
        })).DefaultBranch);
    }

    [Theory]
    [InlineData("create", "feature", "branch", "refs/heads/feature")]
    [InlineData("delete", "v1", "tag", "refs/tags/v1")]
    [InlineData("create", "refs/heads/main", "branch", "refs/heads/main")]
    public void CreateAndDeleteBecomeAFullRefToReadFromGit(string eventName, string refName, string refType, string expected) =>
        Assert.Equal(new GitHubRefEvent(Url, expected),
            Parse(eventName, new { repository = Repository, @ref = refName, ref_type = refType }));

    [Theory]
    [InlineData("opened", "open", false, GitSignalTypes.PullRequestOpened)]
    [InlineData("reopened", "open", false, GitSignalTypes.PullRequestOpened)]
    [InlineData("synchronize", "open", false, GitSignalTypes.PullRequestUpdated)]
    [InlineData("ready_for_review", "open", false, GitSignalTypes.PullRequestUpdated)]
    [InlineData("closed", "closed", false, GitSignalTypes.PullRequestClosed)]
    [InlineData("closed", "closed", true, GitSignalTypes.PullRequestMerged)]
    [InlineData("labeled", "open", false, null)]
    [InlineData("edited", "closed", false, null)]
    public void PullRequestActionsMapToSignalTypesOrAreIgnored(string action, string state, bool merged, string? expected)
    {
        var evt = Parse("pull_request", new
        {
            action,
            repository = Repository,
            pull_request = new
            {
                id = 1001, number = 7, title = "Add login", state, draft = false, merged, merge_commit_sha = TestData.Sha1Next,
                head = new { @ref = "feature", sha = TestData.Sha1 }, @base = new { @ref = "main", sha = TestData.Sha1 }
            }
        });
        if (expected is null)
        {
            Assert.Null(evt);
            return;
        }
        var pr = Assert.IsType<GitHubPullRequestEvent>(evt);
        Assert.Equal(expected, pr.SignalType);
        Assert.Equal((7, "feature", "main"), (pr.PullRequest.Number, pr.PullRequest.SourceRef, pr.PullRequest.TargetRef));
        Assert.Equal(merged ? TestData.Sha1Next : null, pr.PullRequest.MergeCommitSha);
    }

    [Fact]
    public void PingNeedsNoActionAndBadDeliveriesAreRejected()
    {
        Assert.Null(GitHubWebhookParser.Parse("ping", "{}"u8));
        Assert.Throws<FormatException>(() => GitHubWebhookParser.Parse("issues", "{}"u8));
        Assert.Throws<FormatException>(() => GitHubWebhookParser.Parse("push", "not json"u8));
        Assert.Throws<FormatException>(() => Parse("push", new { @ref = "refs/heads/main" }));
        Assert.Throws<FormatException>(() => Parse("push", new { repository = Repository, @ref = "refs/heads/main" }));
        Assert.Throws<FormatException>(() => Parse("push", new
        {
            repository = Repository, @ref = "refs/notes/commits", before = TestData.Sha1, after = TestData.Sha1Next
        }));
        Assert.Throws<FormatException>(() => Parse("create", new { repository = Repository, @ref = "x", ref_type = "repository" }));
    }
}
