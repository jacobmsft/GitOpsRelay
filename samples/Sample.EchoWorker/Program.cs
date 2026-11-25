using System.Text.Json;
using Azure;
using GitOpsRelay.Client;
using GitOpsRelay.Contracts;
using GitOpsRelay.Hosting.Azure;
using GitOpsRelay.Queues.AzureStorage;

if (args is not ([] or ["--once"]))
{
    Console.Error.WriteLine("Usage: Sample.EchoWorker [--once]");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var storage = new StorageClients(Environment.GetEnvironmentVariable);
    var queue = storage.Queue();
    if (storage.IsLocal) await queue.CreateIfNotExistsAsync(cancellationToken: stop.Token);

    var consumer = new GitSignalClient(new AzureStorageQueueConsumer(queue));
    var once = args.Length == 1;
    Console.Error.WriteLine($"Listening on queue '{queue.Name}'.");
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
