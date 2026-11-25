using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Data.Tables;
using Azure.Storage.Queues;
using GitOpsRelay.Contracts;
using GitOpsRelay.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace GitOpsRelay.IntegrationTests;

/// <summary>
/// Runs the real relay host in-process, against uniquely named Azurite resources or a temporary SQLite file.
/// </summary>
internal sealed class TestRelay : IAsyncDisposable
{
    private TestRelay(WebApplication app, Dictionary<string, string?> settings)
    {
        App = app;
        SqlitePath = settings.GetValueOrDefault("GITOPSRELAY_SQLITE_PATH");
        Queue = new QueueClient("UseDevelopmentStorage=true", settings["GITOPSRELAY_QUEUE_NAME"]);
        Table = new TableClient("UseDevelopmentStorage=true", settings["GITOPSRELAY_TABLE_NAME"]);
        Http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public WebApplication App { get; }
    public string? SqlitePath { get; }
    public QueueClient Queue { get; }
    public TableClient Table { get; }
    public HttpClient Http { get; }

    public static Task<TestRelay> StartAsync(Dictionary<string, string?> settings) => StartCoreAsync(settings, sqlite: false);

    public static Task<TestRelay> StartSqliteAsync(Dictionary<string, string?> settings) => StartCoreAsync(settings, sqlite: true);

    private static async Task<TestRelay> StartCoreAsync(Dictionary<string, string?> settings, bool sqlite)
    {
        var name = Guid.NewGuid().ToString("N");
        settings["GITOPSRELAY_STORAGE_MODE"] = sqlite ? "sqlite" : "azurite";
        if (sqlite) settings["GITOPSRELAY_SQLITE_PATH"] = TestSqlite.NewPath();
        settings["GITOPSRELAY_TABLE_ENDPOINT"] = "";
        settings["GITOPSRELAY_QUEUE_ENDPOINT"] = "";
        settings.TryAdd("GITOPSRELAY_TABLE_NAME", "Relay" + name);
        settings.TryAdd("GITOPSRELAY_QUEUE_NAME", "relay-" + name);
        settings.TryAdd("GITOPSRELAY_POLLING", "false");
        var app = await RelayHost.BuildAsync(builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(settings);
        });
        await app.StartAsync();
        return new TestRelay(app, settings);
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        if (SqlitePath is not null)
        {
            TestSqlite.Delete(SqlitePath);
            return;
        }
        await Queue.DeleteIfExistsAsync();
        try { await Table.DeleteAsync(); }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404) { }
    }

    /// <summary>A client for the relay's pull API, sending <paramref name="token"/> as the bearer token if given.</summary>
    public HttpClient PullClient(string? token)
    {
        var client = new HttpClient { BaseAddress = Http.BaseAddress };
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Signs a GitHub-style delivery with <paramref name="secret"/> and posts it to the relay.</summary>
    public async Task<HttpStatusCode> SendGitHubAsync(string kind, object payload, string secret, string? delivery = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/github") { Content = new ByteArrayContent(bytes) };
        request.Headers.Add("X-GitHub-Event", kind);
        request.Headers.Add("X-GitHub-Delivery", delivery ?? Guid.NewGuid().ToString());
        request.Headers.Add("X-Hub-Signature-256",
            "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bytes)));
        using var response = await Http.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>Removes and returns every signal currently visible in the relay's queue.</summary>
    public async Task<List<GitSignal>> ReceiveSignalsAsync()
    {
        var signals = new List<GitSignal>();
        foreach (var message in (await Queue.ReceiveMessagesAsync(32)).Value)
        {
            signals.Add(JsonSerializer.Deserialize(message.Body, GitSignalJsonContext.Default.GitSignal)!);
            await Queue.DeleteMessageAsync(message.MessageId, message.PopReceipt);
        }
        return signals;
    }
}
