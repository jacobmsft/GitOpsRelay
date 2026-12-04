using GitOpsRelay.Contracts;
using GitOpsRelay.Core.State;
using Microsoft.Data.Sqlite;

namespace GitOpsRelay.Storage.Sqlite;

/// <summary>
/// Cleanup for the SQLite state tables. One transaction removes a stale repository's refs and its baseline
/// together, so a repository is never left half deleted.
/// </summary>
public sealed class SqliteStateCleanup(SqliteDatabase database, TimeProvider clock) : IStateCleanup
{
    public async ValueTask MarkPolledAsync(CanonicalRepositoryId repositoryId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE baselines SET last_polled = $now WHERE repository = $repo";
        command.Parameters.AddWithValue("$now", clock.GetUtcNow().ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$repo", repositoryId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async ValueTask<StateCleanupResult> CleanUpAsync(StateCleanupPolicy policy, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var transaction = connection.BeginTransaction();
        var expired = await ExecuteAsync(connection, "DELETE FROM dedup WHERE expires < $before",
            policy.ExpiredBefore, cancellationToken);
        var deletedRefs = await ExecuteAsync(connection,
            "DELETE FROM ref_snapshots WHERE object_id IS NULL AND updated_at < $before", policy.DeletedRefsBefore,
            cancellationToken);
        var repositories = 0;
        if (policy.NotPolledSince is { } cutoff)
        {
            await ExecuteAsync(connection, """
                DELETE FROM ref_snapshots
                WHERE repository IN (SELECT repository FROM baselines WHERE last_polled < $before)
                """, cutoff, cancellationToken);
            await ExecuteAsync(connection, """
                DELETE FROM repository_checks
                WHERE repository IN (SELECT repository FROM baselines WHERE last_polled < $before)
                """, cutoff, cancellationToken);
            repositories = await ExecuteAsync(connection, "DELETE FROM baselines WHERE last_polled < $before",
                cutoff, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new(expired, deletedRefs, repositories);
    }

    private static async Task<int> ExecuteAsync(SqliteConnection connection, string sql, DateTimeOffset before,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$before", before.ToUnixTimeMilliseconds());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
