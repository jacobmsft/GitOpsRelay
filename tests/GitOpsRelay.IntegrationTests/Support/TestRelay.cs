using Azure.Data.Tables;
using Azure.Storage.Queues;
using GitOpsRelay.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace GitOpsRelay.IntegrationTests;

/// <summary>
/// Runs the real relay host in-process, against uniquely named Azurite resources.
/// </summary>
internal sealed class TestRelay : IAsyncDisposable
{
    private TestRelay(WebApplication app, Dictionary<string, string?> settings)
    {
        App = app;
        Queue = new QueueClient("UseDevelopmentStorage=true", settings["GITOPSRELAY_QUEUE_NAME"]);
        Table = new TableClient("UseDevelopmentStorage=true", settings["GITOPSRELAY_TABLE_NAME"]);
        Http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public WebApplication App { get; }
    public QueueClient Queue { get; }
    public TableClient Table { get; }
    public HttpClient Http { get; }

    public static async Task<TestRelay> StartAsync(Dictionary<string, string?> settings)
    {
        var name = Guid.NewGuid().ToString("N");
        settings["GITOPSRELAY_STORAGE_MODE"] = "azurite";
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
        await Queue.DeleteIfExistsAsync();
        try { await Table.DeleteAsync(); }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404) { }
    }
}
