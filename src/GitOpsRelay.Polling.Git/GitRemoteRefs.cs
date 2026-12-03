namespace GitOpsRelay.Polling.Git;

/// <summary>
/// What a remote advertises: its branches and tags by full name (such as <c>refs/heads/main</c>), and the
/// branch its HEAD points to. <see cref="DefaultBranch"/> is null when the remote doesn't say, as for an
/// empty repository.
/// </summary>
public sealed record GitRemoteRefs(IReadOnlyDictionary<string, string> Refs, string? DefaultBranch);
