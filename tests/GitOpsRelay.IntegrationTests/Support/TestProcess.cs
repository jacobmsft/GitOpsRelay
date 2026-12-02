using System.Diagnostics;

namespace GitOpsRelay.IntegrationTests;

/// <summary>Runs a built app from the test output folder as a separate process, as a user would.</summary>
internal static class TestProcess
{
    /// <summary>Runs <paramref name="assembly"/> against local Azurite unless <paramref name="env"/> says otherwise.</summary>
    public static async Task<(int Code, string Output, string Error)> RunAsync(
        string assembly, string argument, Dictionary<string, string> env)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, assembly), argument }
        };
        info.Environment["GITOPSRELAY_STORAGE_MODE"] = "azurite";
        info.Environment.Remove("GITOPSRELAY_QUEUE_ENDPOINT");
        info.Environment.Remove("GITOPSRELAY_TABLE_ENDPOINT");
        foreach (var (key, value) in env) info.Environment[key] = value;
        using var app = Process.Start(info)!;
        var stdout = app.StandardOutput.ReadToEndAsync();
        var stderr = app.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await app.WaitForExitAsync(timeout.Token); }
        finally { if (!app.HasExited) app.Kill(entireProcessTree: true); }
        return (app.ExitCode, await stdout, await stderr);
    }

    public static Task<(int Code, string Output, string Error)> RunRelayOnceAsync(Dictionary<string, string> env) =>
        RunAsync("GitOpsRelay.Server.dll", "--poll-once", env);

    /// <summary>Runs the echo worker once against a local Azurite queue.</summary>
    public static Task<(int Code, string Output, string Error)> RunEchoWorkerOnceAsync(string azuriteQueue) =>
        RunAsync("Sample.EchoWorker.dll", "--once", new() { ["GITOPSRELAY_QUEUE_NAME"] = azuriteQueue });

    /// <summary>Runs the echo worker once against a relay's HTTP pull API.</summary>
    public static Task<(int Code, string Output, string Error)> RunEchoWorkerOnceViaPullApiAsync(
        Uri relay, string token, string subscription) =>
        RunAsync("Sample.EchoWorker.dll", "--once", new()
        {
            ["GITOPSRELAY_PULL_URL"] = relay.AbsoluteUri,
            ["GITOPSRELAY_PULL_TOKEN"] = token,
            ["GITOPSRELAY_QUEUE_NAME"] = subscription
        });
}
