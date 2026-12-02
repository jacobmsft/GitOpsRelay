using GitOpsRelay.Hosting.Azure;

namespace GitOpsRelay.Providers.Tests;

public sealed class StorageConfigurationTests
{
    [Fact]
    public void AzureModeRequiresExplicitEndpointsAndNeverFallsBackToLocalStorage()
    {
        var settings = new Dictionary<string, string>();
        StorageClients Configure() => new(key => settings.GetValueOrDefault(key));
        Assert.True(Configure().IsLocal);
        settings["GITOPSRELAY_STORAGE_MODE"] = "azure";
        Assert.Throws<ArgumentException>(() => Configure().Queue());
        Assert.Throws<ArgumentException>(() => Configure().Table());
        settings["GITOPSRELAY_QUEUE_ENDPOINT"] = "https://example.queue.core.windows.net";
        Assert.Equal("https://example.queue.core.windows.net/gitopsrelay-signals", Configure().Queue().Uri.AbsoluteUri);
        settings["GITOPSRELAY_TABLE_ENDPOINT"] = "https://example.table.core.windows.net";
        Assert.Equal("example.table.core.windows.net", Configure().Table().Uri.Host);
        settings["GITOPSRELAY_STORAGE_MODE"] = "azurite";
        Assert.Throws<ArgumentException>(() => Configure());
    }
}
