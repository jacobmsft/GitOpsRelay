using GitOpsRelay.Polling.Git;

namespace GitOpsRelay.IntegrationTests;

public sealed class GitCliRefReaderTests
{
    [Fact]
    public async Task ReadsRealBranchMovesAndUnpeeledTagsAndDistinguishesFailedReads()
    {
        using var repo = await TestGitRepository.CreateAsync();
        var reader = new GitCliRefReader();
        Assert.Empty(await reader.ReadAsync(repo.Location));

        var a = await repo.CommitAsync("A");
        Assert.Equal(a, (await reader.ReadAsync(repo.Location))["refs/heads/main"]);
        await repo.GitAsync("tag", "-a", "v1", "-m", "first");
        var tag = await repo.GitAsync("rev-parse", "refs/tags/v1");
        var b = await repo.CommitAsync("B");

        var refs = await reader.ReadAsync(repo.Location);
        Assert.NotEqual(a, b);
        Assert.Equal(b, refs["refs/heads/main"]);
        Assert.Equal(tag, refs["refs/tags/v1"]);
        Assert.Equal(2, refs.Count);
        await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(Path.Combine(repo.Location, "missing")));
    }
}
