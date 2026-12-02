using System.Globalization;
using System.Runtime.CompilerServices;
using GitOpsRelay.Contracts;
using GitOpsRelay.Core.Polling;
using GitOpsRelay.Core.State;
using Microsoft.Data.Sqlite;

namespace GitOpsRelay.Storage.Sqlite;

/// <summary>
/// Local-development snapshot store. Same rules as the Azure Tables store: one versioned row per
/// ref, deleted refs keep a tombstone row, and writes succeed only if the expected version matches.
/// </summary>
public sealed class SqliteRefSnapshotStore(SqliteDatabase database) : IRefSnapshotStore
{
    public async IAsyncEnumerable<RefSnapshot> ListActiveRefsAsync(CanonicalRepositoryId repositoryId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ref_name, object_id, version FROM ref_snapshots
            WHERE repository = $repo AND object_id IS NOT NULL
            """;
        command.Parameters.AddWithValue("$repo", repositoryId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            yield return Snapshot(repositoryId.Value, reader.GetString(0), reader.GetString(1), reader.GetInt64(2));
    }

    public async ValueTask<RefSnapshot?> ReadRefAsync(CanonicalRepositoryId repositoryId, string refName,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        return await ReadAsync(connection, repositoryId.Value, refName, cancellationToken);
    }

    public async ValueTask<RefSnapshotSaveResult> TryCompareAndSwapRefAsync(CanonicalRepositoryId repositoryId,
        string refName, string? expectedVersion, string? objectId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Parameters.AddWithValue("$repo", repositoryId.Value);
        command.Parameters.AddWithValue("$ref", refName);
        command.Parameters.AddWithValue("$oid", (object?)objectId ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (expectedVersion is null)
        {
            command.CommandText = """
                INSERT INTO ref_snapshots (repository, ref_name, object_id, version, updated_at)
                VALUES ($repo, $ref, $oid, 1, $now)
                ON CONFLICT DO NOTHING RETURNING version
                """;
        }
        else
        {
            if (!long.TryParse(expectedVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var version))
                throw new ArgumentException("Expected a version token issued by this store.", nameof(expectedVersion));
            command.CommandText = """
                UPDATE ref_snapshots SET object_id = $oid, version = version + 1, updated_at = $now
                WHERE repository = $repo AND ref_name = $ref AND version = $version RETURNING version
                """;
            command.Parameters.AddWithValue("$version", version);
        }

        if (await command.ExecuteScalarAsync(cancellationToken) is long saved)
            return new(RefSnapshotSaveStatus.Saved, Snapshot(repositoryId.Value, refName, objectId, saved));

        var current = await ReadAsync(connection, repositoryId.Value, refName, cancellationToken);
        return new(current is null or { IsActive: false } ? RefSnapshotSaveStatus.ConflictDeleted
            : RefSnapshotSaveStatus.ConflictModified, current);
    }

    public async ValueTask<bool> IsBaselineSeededAsync(CanonicalRepositoryId repositoryId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM baselines WHERE repository = $repo";
        command.Parameters.AddWithValue("$repo", repositoryId.Value);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async ValueTask<bool> TrySeedBaselineAsync(CanonicalRepositoryId repositoryId,
        IAsyncEnumerable<RefSnapshotSeed> refs, CancellationToken cancellationToken = default)
    {
        if (await IsBaselineSeededAsync(repositoryId, cancellationToken)) return true;
        await foreach (var seed in refs.WithCancellation(cancellationToken))
            await TryCompareAndSwapRefAsync(repositoryId, seed.RefName, null, seed.ObjectId, cancellationToken);

        await using var connection = await database.OpenAsync(SqliteStateSchema.Sql, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO baselines (repository, last_polled) VALUES ($repo, $now) ON CONFLICT DO NOTHING";
        command.Parameters.AddWithValue("$repo", repositoryId.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    private static async Task<RefSnapshot?> ReadAsync(SqliteConnection connection, string repository, string refName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT object_id, version FROM ref_snapshots WHERE repository = $repo AND ref_name = $ref";
        command.Parameters.AddWithValue("$repo", repository);
        command.Parameters.AddWithValue("$ref", refName);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return Snapshot(repository, refName, reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetInt64(1));
    }

    private static RefSnapshot Snapshot(string repository, string refName, string? objectId, long version) =>
        new(repository, refName, objectId, version.ToString(CultureInfo.InvariantCulture));
}
