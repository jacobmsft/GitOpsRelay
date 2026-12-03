using GitOpsRelay.Polling.Git;

namespace GitOpsRelay.IntegrationTests;

public sealed class GitCliRefReaderTests
{
    [Fact]
    public async Task ReadsRealBranchMovesUnpeeledTagsAndDefaultBranchAndDistinguishesFailedReads()
    {
        using var repo = await TestGitRepository.CreateAsync();
        var reader = new GitCliRefReader();
        var empty = await reader.ReadAsync(repo.Location);
        Assert.Empty(empty.Refs);
        Assert.Null(empty.DefaultBranch);

        var a = await repo.CommitAsync("A");
        Assert.Equal(a, (await reader.ReadAsync(repo.Location)).Refs["refs/heads/main"]);
        await repo.GitAsync("tag", "-a", "v1", "-m", "first");
        var tag = await repo.GitAsync("rev-parse", "refs/tags/v1");
        await repo.GitAsync("branch", "feature");
        var b = await repo.CommitAsync("B");

        var remote = await reader.ReadAsync(repo.Location);
        Assert.NotEqual(a, b);
        Assert.Equal(b, remote.Refs["refs/heads/main"]);
        Assert.Equal(a, remote.Refs["refs/heads/feature"]);
        Assert.Equal(tag, remote.Refs["refs/tags/v1"]);
        Assert.Equal(3, remote.Refs.Count);
        Assert.Equal("refs/heads/main", remote.DefaultBranch);
        await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync(Path.Combine(repo.Location, "missing")));
    }
}
