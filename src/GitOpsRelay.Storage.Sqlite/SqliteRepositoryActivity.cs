using GitOpsRelay.Core.State;
using Microsoft.Data.Sqlite;

namespace GitOpsRelay.Storage.Sqlite;

public sealed class SqliteRepositoryActivity(SqliteDatabase database) : IRepositoryActivity
{
    public async ValueTask<RepositoryActivity> ReadAsync(DateTimeOffset changedSince, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        var lastChecked = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT c.repository, c.last_checked FROM repository_checks c
                JOIN baselines b ON b.repository = c.repository
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                lastChecked[reader.GetString(0)] = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT DISTINCT repository FROM ref_snapshots WHERE updated_at >= $since";
            command.Parameters.AddWithValue("$since", changedSince.ToUnixTimeMilliseconds());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) changed.Add(reader.GetString(0));
        }
        return new(lastChecked, changed);
    }

    public async ValueTask MarkCheckedAsync(string repositoryId, DateTimeOffset checkedAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO repository_checks (repository, last_checked)
            SELECT repository, $at FROM baselines WHERE repository = $repo
            ON CONFLICT (repository) DO UPDATE SET last_checked = excluded.last_checked
            """;
        command.Parameters.AddWithValue("$repo", repositoryId);
        command.Parameters.AddWithValue("$at", checkedAt.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
