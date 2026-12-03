namespace GitOpsRelay.Polling.Git;

/// <summary>Which of a repository's refs the relay saves and reports changes for.</summary>
public enum TrackedRefs
{
    /// <summary>Every branch and tag.</summary>
    All,

    /// <summary>
    /// Only the default branch (the one the remote's HEAD points to), which keeps saved state and signals
    /// small for consumers that only care about it, such as full-repository scanners.
    /// </summary>
    DefaultBranch,
}

/// <summary>The one rule polling and webhooks share, so both report the same refs.</summary>
public static class TrackedRefsExtensions
{
    /// <summary>
    /// Whether a change to <paramref name="refName"/> is tracked, given the repository's default branch.
    /// With an unknown default branch, only <see cref="TrackedRefs.All"/> tracks it.
    /// </summary>
    public static bool Includes(this TrackedRefs tracked, string refName, string? defaultBranch) =>
        tracked == TrackedRefs.All || refName == defaultBranch;

    /// <summary>The advertised refs that are tracked.</summary>
    /// <exception cref="InvalidDataException">
    /// Only the default branch is tracked, but the remote has refs and doesn't name its default branch.
    /// </exception>
    public static IReadOnlyDictionary<string, string> Select(this TrackedRefs tracked, GitRemoteRefs remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (tracked == TrackedRefs.All) return remote.Refs;
        if (remote.DefaultBranch is null && remote.Refs.Count != 0)
            throw new InvalidDataException("The remote doesn't report its default branch.");
        return remote.Refs.Where(pair => pair.Key == remote.DefaultBranch)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }
}
