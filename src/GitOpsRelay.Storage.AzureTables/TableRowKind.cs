namespace GitOpsRelay.Storage.AzureTables;

/// <summary>
/// The relay keeps all its state in one table, so every row has a <c>Kind</c> column saying what it is.
/// That makes the table readable in the portal and lets cleanup find each kind of row.
/// </summary>
internal static class TableRowKind
{
    public const string Column = "Kind";

    /// <summary>Where one branch or tag points: <c>Repository</c>, <c>RefName</c>, <c>ObjectId</c>, <c>Active</c>.</summary>
    public const string Ref = "ref";

    /// <summary>
    /// One per repository, written after its first look: <c>Repository</c>; <c>LastPolled</c>, which says a relay
    /// still polls it; and, when quiet repositories are checked less often, <c>LastChecked</c>, its last
    /// scheduled check.
    /// </summary>
    public const string Baseline = "baseline";

    /// <summary>A change that was sent, or is being sent: <c>Committed</c>, <c>Expires</c>.</summary>
    public const string Dedup = "dedup";

    /// <summary>Which relay instance may poll a repository, and until when: <c>Owner</c>, <c>Expires</c>.</summary>
    public const string Lock = "lock";
}
