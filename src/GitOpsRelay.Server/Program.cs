using GitOpsRelay.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

if (args is not ([] or ["--poll-once"]))
{
    Console.Error.WriteLine("Usage: GitOpsRelay.Server [--poll-once]");
    return 2;
}

WebApplication app;
try
{
    app = await RelayHost.BuildAsync();
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

await using (app)
{
    if (args is not ["--poll-once"])
    {
        await app.RunAsync();
        return 0;
    }

    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    try
    {
        await app.Services.GetRequiredService<RelayRepositories>().PollAll().RunOnceAsync(stop.Token);
    }
    catch (AggregateException ex)
    {
        foreach (var failure in ex.InnerExceptions)
            Console.Error.WriteLine($"{failure.Message} {failure.InnerException?.Message}");
        return 1;
    }

    Console.WriteLine("Poll completed.");
    return 0;
}
