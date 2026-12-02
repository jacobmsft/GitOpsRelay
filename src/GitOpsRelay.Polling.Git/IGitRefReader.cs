namespace GitOpsRelay.Polling.Git;

public interface IGitRefReader
{
    Task<IReadOnlyDictionary<string, string>> ReadAsync(
        string repository, CancellationToken cancellationToken = default);
}
