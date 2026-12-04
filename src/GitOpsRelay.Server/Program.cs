using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.State;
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
    var exitCode = 0;
    var round = await app.Services.GetRequiredService<PollScheduler>().RunRoundAsync(stop.Token);
    foreach (var failure in round.Failures)
        Console.Error.WriteLine($"{failure.Message} {failure.InnerException?.Message}");
    if (round.Failures.Count == 0) Console.WriteLine("Poll completed.");
    else exitCode = 1;

    // Clean up even if a repository couldn't be read, so one broken remote doesn't stop cleanup for good.
    try
    {
        await app.Services.GetRequiredService<StateCleanupService>().RunOnceAsync(stop.Token);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"State cleanup failed: {ex.Message}");
        exitCode = 1;
    }
    return exitCode;
}
