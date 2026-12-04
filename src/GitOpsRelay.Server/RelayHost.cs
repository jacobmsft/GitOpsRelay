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
using Microsoft.Extensions.Logging;

namespace GitOpsRelay.Server;

public sealed record RelayRepository(RepositoryReference Reference, CanonicalRepositoryId Id, GitPollCycle Cycle);

public sealed class RelayRepositories(IReadOnlyList<RelayRepository> items)
{
    public IReadOnlyList<RelayRepository> Items { get; } = items;

    public RelayRepository? Find(CanonicalRepositoryId id) => Items.FirstOrDefault(item => item.Id == id);
}

public static class RelayHost
{
    private static readonly TimeSpan ReservationTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DedupWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultRepositoryRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan MinimumRepositoryRetention = TimeSpan.FromDays(1);
    private const int DefaultPollParallelism = 8;
    private const int MaxPollParallelism = 64;
    private static readonly TimeSpan DefaultBusyWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// Builds one host for every configured repository: <c>/healthz</c>, the GitHub
    /// webhook endpoint when a secret is configured, the polling scheduler unless
    /// <c>GITOPSRELAY_POLLING=false</c>, hourly state cleanup, and in SQLite mode the pull
    /// API for configured subscriptions. Configuration errors throw <see cref="ArgumentException"/>.
    /// </summary>
    public static async Task<WebApplication> BuildAsync(Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        configure?.Invoke(builder);
        var config = builder.Configuration;
        var entries = ReadRepositories(config);
        var subscriptions = ReadSubscriptions(config);
        var secret = config["GITOPSRELAY_WEBHOOK_SECRET"];
        var polling = config.GetValue("GITOPSRELAY_POLLING", true);
        var interval = config.GetValue<TimeSpan?>("GITOPSRELAY_POLL_INTERVAL");
        var retention = config.GetValue<TimeSpan?>("GITOPSRELAY_REPOSITORY_RETENTION") ?? DefaultRepositoryRetention;
        if (retention < MinimumRepositoryRetention)
            throw new ArgumentException("GITOPSRELAY_REPOSITORY_RETENTION must be at least one day, for example 7.00:00:00.");
        var trackedRefs = ReadTrackedRefs(config);
        var parallelism = config.GetValue<int?>("GITOPSRELAY_POLL_PARALLELISM") ?? DefaultPollParallelism;
        if (parallelism is < 1 or > MaxPollParallelism)
            throw new ArgumentException($"GITOPSRELAY_POLL_PARALLELISM must be between 1 and {MaxPollParallelism}.");
        var quietInterval = config.GetValue<TimeSpan?>("GITOPSRELAY_QUIET_INTERVAL");
        if (quietInterval <= TimeSpan.Zero)
            throw new ArgumentException("GITOPSRELAY_QUIET_INTERVAL must be positive, for example 1.00:00:00.");
        var busyWindow = config.GetValue<TimeSpan?>("GITOPSRELAY_BUSY_WINDOW") ?? DefaultBusyWindow;
        if (busyWindow <= TimeSpan.Zero)
            throw new ArgumentException("GITOPSRELAY_BUSY_WINDOW must be positive, for example 7.00:00:00.");
        var clock = TimeProvider.System;
        var state = await OpenStateAsync(config, subscriptions, clock);
        var normalizer = new GitSignalNormalizer();
        var detector = new RefSnapshotDiffEngine(normalizer);
        var writer = new RefTransitionWriter(state.Store, state.Dedup, state.Publisher, ReservationTtl, DedupWindow);
        var http = new HttpClient();
        var repos = new RelayRepositories(entries.Select(entry =>
        {
            IGitRefReader reader = Uri.TryCreate(entry.Remote, UriKind.Absolute, out var remote)
                && remote.Scheme is "http" or "https" ? new GitHttpRefReader(http) : new GitCliRefReader();
            var cycle = new GitPollCycle(entry.Remote, entry.Reference, reader, state.Store, detector, writer, clock, state.Leases,
                trackedRefs: trackedRefs);
            return new RelayRepository(entry.Reference, entry.Id, cycle);
        }).ToArray());

        builder.Services.AddSingleton(http);
        builder.Services.AddSingleton(repos);
        // Without polling nothing records that repositories are still watched, so keep them all.
        IReadOnlyCollection<CanonicalRepositoryId> polled = polling ? repos.Items.Select(item => item.Id).ToArray() : [];
        builder.Services.AddSingleton(services => new StateCleanupService(state.Cleanup, polled, clock,
            polling ? retention : null, services.GetRequiredService<ILogger<StateCleanupService>>()));
        builder.Services.AddHostedService(services => services.GetRequiredService<StateCleanupService>());
        var schedule = quietInterval is { } quiet
            ? new QuietRepositorySchedule(state.Activity, quiet, busyWindow, clock) : null;
        builder.Services.AddSingleton(services => new PollScheduler(
            repos.Items.Select(item => new ScheduledRepository(item.Id.Value, item.Cycle)).ToArray(), parallelism,
            services.GetRequiredService<ILogger<PollScheduler>>(), schedule));
        if (polling)
        {
            builder.Services.AddSingleton<IPollCycle>(services => services.GetRequiredService<PollScheduler>());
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
        if (state.PullQueue is { } pullQueue && subscriptions.Count != 0)
            app.MapPullApi(pullQueue, subscriptions);

        return app;
    }

    private sealed record State(IRefSnapshotStore Store, ISignalDeduplicator Dedup, ISignalQueuePublisher Publisher,
        IDistributedPollLeaseProvider? Leases, IStateCleanup Cleanup, IRepositoryActivity Activity,
        SqliteSignalQueue? PullQueue);

    private static async Task<State> OpenStateAsync(IConfiguration config, List<PullSubscription> subscriptions,
        TimeProvider clock)
    {
        var queueName = config["GITOPSRELAY_QUEUE_NAME"] is { Length: > 0 } name ? name : StorageClients.DefaultQueueName;
        if (!string.Equals(config["GITOPSRELAY_STORAGE_MODE"], "sqlite", StringComparison.OrdinalIgnoreCase))
        {
            if (subscriptions.Count != 0)
                throw new ArgumentException("GITOPSRELAY_SUBSCRIPTIONS configures the pull API over the SQLite queue; set GITOPSRELAY_STORAGE_MODE=sqlite.");
            var storage = new StorageClients(key => config[key]);
            var table = storage.Table();
            var queue = storage.Queue();
            if (storage.IsLocal)
            {
                await table.CreateIfNotExistsAsync();
                await queue.CreateIfNotExistsAsync();
            }
            return new(new AzureTableRefSnapshotStore(table), new AzureTableSignalDeduplicator(table, clock),
                new AzureStorageQueuePublisher(queue), new AzureTablePollLeaseProvider(table, clock),
                new AzureTableStateCleanup(table, clock), new AzureTableRepositoryActivity(table), null);
        }

        if (config["GITOPSRELAY_TABLE_ENDPOINT"] is { Length: > 0 } || config["GITOPSRELAY_QUEUE_ENDPOINT"] is { Length: > 0 })
            throw new ArgumentException("Azure endpoints require GITOPSRELAY_STORAGE_MODE=azure.");
        foreach (var subscription in subscriptions.Where(s => s.Name != queueName))
            throw new ArgumentException($"Subscription '{subscription.Name}' must name the relay's queue, '{queueName}'.");
        var database = new SqliteDatabase(config["GITOPSRELAY_SQLITE_PATH"] is { Length: > 0 } path ? path : "gitopsrelay.db");
        var sqliteQueue = new SqliteSignalQueue(database, queueName, clock, config.GetValue<TimeSpan?>("GITOPSRELAY_PULL_LEASE_DURATION"));
        // A SQLite file serves one host, so no cross-instance poll lease is needed.
        return new(new SqliteRefSnapshotStore(database), new SqliteSignalDeduplicator(database, clock), sqliteQueue, null,
            new SqliteStateCleanup(database, clock), new SqliteRepositoryActivity(database), sqliteQueue);
    }

    private static TrackedRefs ReadTrackedRefs(IConfiguration config) => config["GITOPSRELAY_TRACKED_REFS"] switch
    {
        null or "" or "all" => TrackedRefs.All,
        "default-branch" => TrackedRefs.DefaultBranch,
        _ => throw new ArgumentException("GITOPSRELAY_TRACKED_REFS must be 'all' or 'default-branch'.")
    };

    private static List<PullSubscription> ReadSubscriptions(IConfiguration config)
    {
        var result = new List<PullSubscription>();
        foreach (var entry in config.GetSection("GITOPSRELAY_SUBSCRIPTIONS").GetChildren())
        {
            var name = entry["Name"];
            var token = entry["Token"];
            if (string.IsNullOrWhiteSpace(name) || token is not { Length: >= 32 })
                throw new ArgumentException($"GITOPSRELAY_SUBSCRIPTIONS:{entry.Key} needs a Name and a Token of at least 32 characters.");
            result.Add(new(name, token));
        }
        return result;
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
