using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using GitOpsRelay.Client;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Queues.Sqlite;
using GitOpsRelay.Server;
using GitOpsRelay.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GitOpsRelay.IntegrationTests;

/// <summary>The relay in SQLite mode with its HTTP pull API: no Azurite or cloud account needed.</summary>
public sealed class PullApiTests
{
    private const string Queue = "signals";

    [Fact]
    public async Task HttpConsumerBehavesLikeTheQueueItReads()
    {
        var token = NewToken();
        await using var relay = await TestRelay.StartSqliteAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://example.org/team/pull.git",
            ["GITOPSRELAY_QUEUE_NAME"] = Queue,
            ["GITOPSRELAY_PULL_LEASE_DURATION"] = "00:00:01",
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Name"] = Queue,
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Token"] = token
        });
        using var client = relay.PullClient(token);
        await QueueContract.DeliversUntilCompletedAsync(
            new SqliteSignalQueue(new SqliteDatabase(relay.SqlitePath!), Queue, TimeProvider.System),
            new HttpSignalQueueConsumer(client, Queue));
    }

    [Fact]
    public async Task OnlyTheSubscriptionTokenCanPullAndTheEchoWorkerReceivesARealChange()
    {
        using var git = await TestGitRepository.CreateAsync();
        var a = await git.CommitAsync("A");
        var token = NewToken();
        await using var relay = await TestRelay.StartSqliteAsync(new()
        {
            ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://example.org/team/pull.git",
            ["GITOPSRELAY_REPOSITORIES:0:Remote"] = git.Location,
            ["GITOPSRELAY_QUEUE_NAME"] = Queue,
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Name"] = Queue,
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Token"] = token
        });
        async Task<HttpStatusCode> Lease(string subscription, string? bearer)
        {
            using var client = relay.PullClient(bearer);
            using var response = await client.PostAsync($"/v1/subscriptions/{subscription}/lease", content: null);
            return response.StatusCode;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Lease(Queue, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Lease(Queue, NewToken()));
        Assert.Equal(HttpStatusCode.Forbidden, await Lease("other", token));

        var poll = relay.App.Services.GetRequiredService<PollScheduler>();
        await poll.RunOnceAsync(default);
        var b = await git.CommitAsync("B");
        await poll.RunOnceAsync(default);

        var worker = await TestProcess.RunEchoWorkerOnceViaPullApiAsync(relay.Http.BaseAddress!, token, Queue);
        Assert.True(worker.Code == 0, worker.Error);
        var signal = JsonSerializer.Deserialize(worker.Output, GitSignalJsonContext.Default.GitSignal)!;
        Assert.Equal("example.org/team/pull", signal.Data.Repository.CanonicalId);
        Assert.Equal((a, b), (signal.Data.Change!.BeforeSha!, signal.Data.Change.AfterSha!));
        using var client = relay.PullClient(token);
        Assert.Empty(await new HttpSignalQueueConsumer(client, Queue).ReceiveAsync(1));
    }

    [Fact]
    public async Task PullConfigurationMistakesAreRejectedBeforeStartup()
    {
        var repo = new Dictionary<string, string?> { ["GITOPSRELAY_REPOSITORIES:0:Url"] = "https://example.org/team/pull.git" };
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartSqliteAsync(new(repo)
        {
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Name"] = "relay-default", ["GITOPSRELAY_SUBSCRIPTIONS:0:Token"] = "too-short"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartSqliteAsync(new(repo)
        {
            ["GITOPSRELAY_QUEUE_NAME"] = Queue,
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Name"] = "not-the-queue", ["GITOPSRELAY_SUBSCRIPTIONS:0:Token"] = NewToken()
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => TestRelay.StartAsync(new(repo)
        {
            ["GITOPSRELAY_SUBSCRIPTIONS:0:Name"] = Queue, ["GITOPSRELAY_SUBSCRIPTIONS:0:Token"] = NewToken()
        }));
        Assert.Throws<ArgumentException>(() => new HttpSignalQueueConsumer(
            new HttpClient { BaseAddress = new Uri("http://relay.example.org") }, Queue));
    }

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
