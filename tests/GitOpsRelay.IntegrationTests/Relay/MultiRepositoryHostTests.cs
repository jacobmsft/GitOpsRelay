using System.Text.Json;
using GitOpsRelay.Contracts;
using GitOpsRelay.Server;
using Microsoft.Extensions.DependencyInjection;

namespace GitOpsRelay.IntegrationTests;

public sealed class MultiRepositoryHostTests
{
    [AzuriteFact]
    public async Task OneHostPollsEveryRepoServesHealthAndIsolatesAFailingRepo()
    {
        using var first = await TestGitRepository.CreateAsync();
        using var second = await TestGitRepository.CreateAsync();
        var firstA = await first.CommitAsync("A");
        var secondA = await second.CommitAsync("A");
        await using var relay = await TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://example.org/team/first.git",
            ["GITOPSRELAY_REPOSITORIES:0:Remote"] = first.Location,
            ["GITOPSRELAY_REPOSITORIES:1:Url"] = "https://example.org/team/second.git",
            ["GITOPSRELAY_REPOSITORIES:1:Remote"] = second.Location,
            ["GITOPSRELAY_REPOSITORIES:2:Url"] = "https://example.org/team/missing.git",
            ["GITOPSRELAY_REPOSITORIES:2:Remote"] = Path.Combine(first.Location, "missing")
        });

        Assert.Equal("ok", await relay.Http.GetStringAsync("/healthz"));
        var poll = relay.App.Services.GetRequiredService<RelayRepositories>().PollAll();
        var baseline = await Assert.ThrowsAsync<AggregateException>(() => poll.RunOnceAsync(default).AsTask());
        Assert.Contains("example.org/team/missing", Assert.Single(baseline.InnerExceptions).Message);
        Assert.Empty((await relay.Queue.PeekMessagesAsync()).Value);

        var firstB = await first.CommitAsync("B");
        var secondB = await second.CommitAsync("B");
        await Assert.ThrowsAsync<AggregateException>(() => poll.RunOnceAsync(default).AsTask());

        var changes = (await relay.Queue.ReceiveMessagesAsync(32)).Value
            .Select(message => JsonSerializer.Deserialize(message.Body, GitSignalJsonContext.Default.GitSignal)!)
            .ToDictionary(signal => signal.Data.Repository.CanonicalId, signal => signal.Data.Change!);
        Assert.Equal(2, changes.Count);
        Assert.Equal((firstA, firstB), (changes["example.org/team/first"].BeforeSha, changes["example.org/team/first"].AfterSha));
        Assert.Equal((secondA, secondB), (changes["example.org/team/second"].BeforeSha, changes["example.org/team/second"].AfterSha));
    }

    [Fact]
    public async Task MissingOrInvalidRepositoryConfigurationIsRejectedBeforeStartup()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new()));
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://token@github.com/octo/app.git"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://github.com/Octo/App.git",
            ["GITOPSRELAY_REPOSITORIES:1:Url"] = "https://github.com/octo/app"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://github.com/octo/app.git",
            ["GITOPSRELAY_TRACKED_REFS"] = "main"
        }));
    }
}
