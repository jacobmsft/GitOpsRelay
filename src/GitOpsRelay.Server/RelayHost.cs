using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Normalization;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Core.State;
using GitOpsRelay.Hosting.Azure;
using GitOpsRelay.Polling.Git;
using GitOpsRelay.Queues.AzureStorage;
using GitOpsRelay.Queues.Sqlite;
using GitOpsRelay.Storage.AzureTables;
using GitOpsRelay.Storage.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GitOpsRelay.Server;

public sealed record RelayRepository(RepositoryReference Reference, CanonicalRepositoryId Id, GitPollCycle Cycle);

public sealed class RelayRepositories(IReadOnlyList<RelayRepository> items)
{
    public IReadOnlyList<RelayRepository> Items { get; } = items;

    public RelayRepository? Find(CanonicalRepositoryId id) => Items.FirstOrDefault(item => item.Id == id);

    public IPollCycle PollAll() =>
        new CompositePollCycle(Items.Select(item => (item.Id.Value, (IPollCycle)item.Cycle)).ToArray());
}

public static class RelayHost
{
    private static readonly TimeSpan ReservationTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DedupWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Builds one host for every configured repository: <c>/healthz</c>, the GitHub
    /// webhook endpoint when a secret is configured, and the polling scheduler unless
    /// <c>GITOPSRELAY_POLLING=false</c>. Configuration errors throw <see cref="ArgumentException"/>.
    /// </summary>
    public static async Task<WebApplication> BuildAsync(Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        configure?.Invoke(builder);
        var config = builder.Configuration;
        var entries = ReadRepositories(config);
        var secret = config["GITOPSRELAY_WEBHOOK_SECRET"];
        var polling = config.GetValue("GITOPSRELAY_POLLING", true);
        var interval = config.GetValue<TimeSpan?>("GITOPSRELAY_POLL_INTERVAL");
        var clock = TimeProvider.System;
        var state = await OpenStateAsync(config, clock);
        var normalizer = new GitSignalNormalizer();
        var detector = new RefSnapshotDiffEngine(normalizer);
        var writer = new RefTransitionWriter(state.Store, state.Dedup, state.Publisher, ReservationTtl, DedupWindow);
        var http = new HttpClient();
        var repos = new RelayRepositories(entries.Select(entry =>
        {
            IGitRefReader reader = Uri.TryCreate(entry.Remote, UriKind.Absolute, out var remote)
                && remote.Scheme is "http" or "https" ? new GitHttpRefReader(http) : new GitCliRefReader();
            var cycle = new GitPollCycle(entry.Remote, entry.Reference, reader, state.Store, detector, writer, clock, state.Leases);
            return new RelayRepository(entry.Reference, entry.Id, cycle);
        }).ToArray());

        builder.Services.AddSingleton(http);
        builder.Services.AddSingleton(repos);
        if (polling)
        {
            builder.Services.AddSingleton(repos.PollAll());
            builder.Services.AddGitOpsRelayPolling(options =>
            {
                if (interval is { } value) options.Interval = value;
            });
        }

        var app = builder.Build();
        app.MapGet("/healthz", () => Results.Text("ok"));
        if (!string.IsNullOrEmpty(secret))
        {
            app.MapGitHubWebhooks(repos, secret, state.Store, writer, normalizer, clock);
        }

        return app;
    }

    private sealed record State(IRefSnapshotStore Store, ISignalDeduplicator Dedup, ISignalQueuePublisher Publisher,
        IDistributedPollLeaseProvider? Leases);

    private static async Task<State> OpenStateAsync(IConfiguration config, TimeProvider clock)
    {
        var queueName = config["GITOPSRELAY_QUEUE_NAME"] is { Length: > 0 } name ? name : StorageClients.DefaultQueueName;
        if (!string.Equals(config["GITOPSRELAY_STORAGE_MODE"], "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            var storage = new StorageClients(key => config[key]);
            var table = storage.Table();
            var queue = storage.Queue();
            if (storage.IsLocal)
            {
                await table.CreateIfNotExistsAsync();
                await queue.CreateIfNotExistsAsync();
            }
            return new(new AzureTableRefSnapshotStore(table), new AzureTableSignalDeduplicator(table, clock),
                new AzureStorageQueuePublisher(queue), new AzureTablePollLeaseProvider(table, clock));
        }

        if (config["GITOPSRELAY_TABLE_ENDPOINT"] is { Length: > 0 } || config["GITOPSRELAY_QUEUE_ENDPOINT"] is { Length: > 0 })
            throw new ArgumentException("Azure endpoints require GITOPSRELAY_STORAGE_MODE=azure.");
        var database = new SqliteDatabase(config["GITOPSRELAY_SQLITE_PATH"] is { Length: > 0 } path ? path : "gitopsrelay.db");
        var sqliteQueue = new SqliteSignalQueue(database, queueName, clock);
        // A SQLite file serves one host, so no cross-instance poll lease is needed.
        return new(new SqliteRefSnapshotStore(database), new SqliteSignalDeduplicator(database, clock), sqliteQueue, null);
    }

    private static List<(RepositoryReference Reference, CanonicalRepositoryId Id, string Remote)> ReadRepositories(IConfiguration config)
    {
        var entries = config.GetSection("GITOPSRELAY_REPOSITORIES").GetChildren().ToList();
        if (entries.Count == 0)
        {
            throw new ArgumentException(
                "Configure at least one repository, for example GITOPSRELAY_REPOSITORIES__0__URL.");
        }

        var seen = new HashSet<CanonicalRepositoryId>();
        var result = new List<(RepositoryReference, CanonicalRepositoryId, string)>();
        foreach (var entry in entries)
        {
            var name = $"GITOPSRELAY_REPOSITORIES:{entry.Key}";
            if (!Uri.TryCreate(entry["Url"], UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0
                || url.Segments.Length < 2)
            {
                throw new ArgumentException($"{name}:Url must be a credential-free HTTP(S) repository URL.");
            }

            var id = CanonicalRepositoryId.FromRemote(url.AbsoluteUri);
            if (!seen.Add(id))
            {
                throw new ArgumentException($"{name} repeats repository {id.Value}.");
            }

            var parts = id.Value.Split('/');
            var reference = new RepositoryReference
            {
                Provider = url.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) ? "github" : "git",
                Host = url.IdnHost,
                Owner = parts.Length > 2 ? parts[1] : null,
                Name = parts[^1],
                CanonicalId = id.Value,
                CloneUrl = url.AbsoluteUri
            };
            var remote = entry["Remote"];
            result.Add((reference, id, string.IsNullOrWhiteSpace(remote) ? url.AbsoluteUri : remote));
        }

        return result;
    }
}
