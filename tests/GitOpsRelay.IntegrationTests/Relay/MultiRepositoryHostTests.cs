using System.Text.Json;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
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
        var poll = relay.App.Services.GetRequiredService<PollScheduler>();
        var baseline = await poll.RunRoundAsync(default);
        Assert.Contains("example.org/team/missing", Assert.Single(baseline.Failures).Message);
        Assert.Empty((await relay.Queue.PeekMessagesAsync()).Value);

        // One broken repository is reported but doesn't fail the round, so the schedule keeps its interval.
        var firstB = await first.CommitAsync("B");
        var secondB = await second.CommitAsync("B");
        await poll.RunOnceAsync(default);

        var changes = (await relay.Queue.ReceiveMessagesAsync(32)).Value
            .Select(message => JsonSerializer.Deserialize(message.Body, GitSignalJsonContext.Default.GitSignal)!)
            .ToDictionary(signal => signal.Data.Repository.CanonicalId, signal => signal.Data.Change!);
        Assert.Equal(2, changes.Count);
        Assert.Equal((firstA, firstB), (changes["example.org/team/first"].BeforeSha, changes["example.org/team/first"].AfterSha));
        Assert.Equal((secondA, secondB), (changes["example.org/team/second"].BeforeSha, changes["example.org/team/second"].AfterSha));
    }

    [AzuriteFact]
    public async Task WithAQuietIntervalRepositoriesThatHaventChangedRecentlyWaitForTheirSlot()
    {
        using var first = await TestGitRepository.CreateAsync();
        using var second = await TestGitRepository.CreateAsync();
        await first.CommitAsync("A");
        await second.CommitAsync("A");
        await using var relay = await TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://example.org/team/first.git",
            ["GITOPSRELAY_REPOSITORIES:0:Remote"] = first.Location,
            ["GITOPSRELAY_REPOSITORIES:1:Url"] = "https://example.org/team/second.git",
            ["GITOPSRELAY_REPOSITORIES:1:Remote"] = second.Location,
            // A slot once in ten years won't fall in the next few seconds.
            ["GITOPSRELAY_QUIET_INTERVAL"] = "3650.00:00:00",
            ["GITOPSRELAY_BUSY_WINDOW"] = "00:00:01"
        });
        var poll = relay.App.Services.GetRequiredService<PollScheduler>();

        Assert.Equal(2, (await poll.RunRoundAsync(default)).Polled);
        await Task.Delay(TimeSpan.FromSeconds(2));
        var quiet = await poll.RunRoundAsync(default);
        Assert.Equal((2, 0), (quiet.Total, quiet.Polled));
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
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://github.com/octo/app.git",
            ["GITOPSRELAY_POLL_PARALLELISM"] = "0"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://github.com/octo/app.git",
            ["GITOPSRELAY_QUIET_INTERVAL"] = "00:00:00"
        }));
    }
}
