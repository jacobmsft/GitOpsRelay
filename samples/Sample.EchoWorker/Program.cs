using System.Net.Http.Headers;
using System.Text.Json;
using Azure;
using GitOpsRelay.Client;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Queues;
using GitOpsRelay.Hosting.Azure;
using GitOpsRelay.Queues.AzureStorage;

if (args is not ([] or ["--once"]))
{
    Console.Error.WriteLine("Usage: Sample.EchoWorker [--once]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var http = new HttpClient();
try
{
    ISignalQueueConsumer source;
    string label;
    var pullUrl = Environment.GetEnvironmentVariable("GITOPSRELAY_PULL_URL");
    if (!string.IsNullOrEmpty(pullUrl))
    {
        // Read through the relay's pull API (SQLite mode) instead of a cloud queue.
        var token = Environment.GetEnvironmentVariable("GITOPSRELAY_PULL_TOKEN");
        if (!Uri.TryCreate(pullUrl, UriKind.Absolute, out var relay) || string.IsNullOrEmpty(token))
        {
            Console.Error.WriteLine("Set GITOPSRELAY_PULL_URL to the relay's address and GITOPSRELAY_PULL_TOKEN to the subscription token.");
            return 2;
        }
        http.BaseAddress = relay;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var subscription = Environment.GetEnvironmentVariable("GITOPSRELAY_QUEUE_NAME") is { Length: > 0 } name
            ? name : StorageClients.DefaultQueueName;
        source = new HttpSignalQueueConsumer(http, subscription);
        label = $"subscription '{subscription}' at {relay.GetLeftPart(UriPartial.Authority)}";
    }
    else
    {
        var storage = new StorageClients(Environment.GetEnvironmentVariable);
        var queue = storage.Queue();
        if (storage.IsLocal) await queue.CreateIfNotExistsAsync(cancellationToken: stop.Token);
        source = new AzureStorageQueueConsumer(queue);
        label = $"queue '{queue.Name}'";
    }

    var consumer = new GitSignalClient(source);
    var once = args.Length == 1;
    Console.Error.WriteLine($"Listening on {label}.");
    do
    {
        await consumer.ProcessOneAsync(async (signal, _, token) =>
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(signal, GitSignalJsonContext.Default.GitSignal));
            await Console.Out.FlushAsync(token);
        }, once ? TimeSpan.Zero : TimeSpan.FromSeconds(2), stop.Token);
    } while (!once && !stop.IsCancellationRequested);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (JsonException)
{
    Console.Error.WriteLine("Invalid GitSignal. The message was not acknowledged.");
    return 1;
}
catch (RequestFailedException ex)
{
    Console.Error.WriteLine($"Queue operation failed ({ex.Status}, {ex.ErrorCode}). Check the endpoint, queue name and access.");
    return 1;
}
catch (HttpRequestException ex)
{
    Console.Error.WriteLine($"Pull API request failed ({(int?)ex.StatusCode}). Check the relay address, subscription and token.");
    return 1;
}
