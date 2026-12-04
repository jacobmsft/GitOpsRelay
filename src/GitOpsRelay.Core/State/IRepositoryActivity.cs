namespace GitOpsRelay.Core.State;

/// <summary>
/// What the poll scheduler needs to check quiet repositories less often: which repositories changed recently, and
/// when each was last checked on schedule. A ref is saved only when a poll or webhook sees it change, or by a
/// repository's first poll, so when its refs were last saved is when the repository last changed.
/// </summary>
public interface IRepositoryActivity
{
    ValueTask<RepositoryActivity> ReadAsync(DateTimeOffset changedSince, CancellationToken cancellationToken);

    /// <summary>Records that a check due at <paramref name="checkedAt"/> succeeded. Does nothing until the
    /// repository's baseline exists.</summary>
    ValueTask MarkCheckedAsync(string repositoryId, DateTimeOffset checkedAt, CancellationToken cancellationToken);
}

/// <param name="LastChecked">The last recorded check of each repository that has a baseline and a recorded check.</param>
/// <param name="Changed">Canonical IDs of the repositories with a ref saved at or after the requested time.</param>
public sealed record RepositoryActivity(IReadOnlyDictionary<string, DateTimeOffset> LastChecked,
    IReadOnlySet<string> Changed);
