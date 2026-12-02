namespace GitOpsRelay.Contracts;

/// <summary>
/// The ref namespaces signals cover. Classifying a ref in one place keeps polling and webhooks
/// reporting the same <see cref="RefChangeInfo.RefType"/> for the same ref.
/// </summary>
public static class GitRefTypes
{
    public const string BranchPrefix = "refs/heads/";
    public const string TagPrefix = "refs/tags/";

    /// <summary>Returns <c>branch</c> or <c>tag</c> for a full ref name, or null for any other ref.</summary>
    public static string? Of(string refName) =>
        refName.StartsWith(BranchPrefix, StringComparison.Ordinal) ? "branch"
        : refName.StartsWith(TagPrefix, StringComparison.Ordinal) ? "tag"
        : null;
}
