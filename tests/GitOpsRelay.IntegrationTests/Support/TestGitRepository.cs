using System.Diagnostics;

namespace GitOpsRelay.IntegrationTests;

/// <summary>A throwaway Git repository on disk. The folder name has a space to catch path-quoting bugs.</summary>
internal sealed class TestGitRepository : IDisposable
{
    private TestGitRepository(string location) => Location = location;

    public string Location { get; }

    public static async Task<TestGitRepository> CreateAsync()
    {
        var location = Path.Combine(AppContext.BaseDirectory, "git repo " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(location);
        var repository = new TestGitRepository(location);
        await repository.GitAsync("init", "-b", "main");
        return repository;
    }

    /// <summary>Runs git in the repository with a fixed identity and no signing or hooks; returns trimmed stdout.</summary>
    public async Task<string> GitAsync(params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Location,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgSign=false", "-c", "tag.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(Location, "no-hooks") }
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var git = Process.Start(info)!;
        var stdout = git.StandardOutput.ReadToEndAsync();
        var stderr = git.StandardError.ReadToEndAsync();
        await Task.WhenAll(stdout, stderr, git.WaitForExitAsync());
        Assert.True(git.ExitCode == 0, await stderr);
        return (await stdout).Trim();
    }

    public async Task<string> CommitAsync(string message)
    {
        await GitAsync("commit", "--allow-empty", "-m", message);
        return await GitAsync("rev-parse", "HEAD");
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(Location, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Location, recursive: true);
    }
}
