namespace GitOpsRelay.Polling.Git;

public interface IGitRefReader
{
    /// <summary>Reads the repository's branches, tags and default branch without fetching any objects.</summary>
    Task<GitRemoteRefs> ReadAsync(string repository, CancellationToken cancellationToken = default);
}
