using Azure.Data.Tables;
using Azure.Identity;
using Azure.Storage.Queues;

namespace GitOpsRelay.Hosting.Azure;

public sealed class StorageClients
{
    public const string DefaultQueueName = "gitopsrelay-signals";

    private readonly Func<string, string?> _get;
    private readonly Lazy<DefaultAzureCredential> _credential = new(() => new DefaultAzureCredential());
    public bool IsLocal { get; }

    public StorageClients(Func<string, string?> get)
    {
        _get = key => get(key) is { Length: > 0 } value ? value : null;
        var mode = _get("GITOPSRELAY_STORAGE_MODE");
        IsLocal = mode?.ToLowerInvariant() switch
        {
            null or "azurite" => true,
            "azure" => false,
            _ => throw new ArgumentException("GITOPSRELAY_STORAGE_MODE must be azurite or azure.")
        };
        if (IsLocal && (_get("GITOPSRELAY_TABLE_ENDPOINT") != null || _get("GITOPSRELAY_QUEUE_ENDPOINT") != null))
            throw new ArgumentException("Azure endpoints require GITOPSRELAY_STORAGE_MODE=azure.");
    }

    public QueueClient Queue()
    {
        var name = _get("GITOPSRELAY_QUEUE_NAME") ?? DefaultQueueName;
        return IsLocal ? new QueueClient("UseDevelopmentStorage=true", name)
            : new QueueServiceClient(Endpoint("QUEUE", "queue"), _credential.Value).GetQueueClient(name);
    }

    public TableClient Table()
    {
        var name = _get("GITOPSRELAY_TABLE_NAME") ?? "GitOpsRelayState";
        return IsLocal ? new TableClient("UseDevelopmentStorage=true", name)
            : new TableServiceClient(Endpoint("TABLE", "table"), _credential.Value).GetTableClient(name);
    }

    private Uri Endpoint(string setting, string service)
    {
        var key = $"GITOPSRELAY_{setting}_ENDPOINT";
        if (!Uri.TryCreate(_get(key), UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0
            || uri.Fragment.Length != 0 || !uri.Host.EndsWith($".{service}.core.windows.net", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Set {key} to the Azure public-cloud HTTPS {service} service endpoint.");
        return uri;
    }
}
