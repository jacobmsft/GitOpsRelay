namespace GitOpsRelay.Storage.Sqlite;

internal static class SqliteStateSchema
{
    // updated_at, last_polled and last_checked are Unix milliseconds. Cleanup uses the first two to find deleted-ref
    // markers and repositories no relay polls anymore; the poll scheduler uses updated_at and last_checked to check
    // quiet repositories less often.
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS ref_snapshots (
            repository TEXT NOT NULL,
            ref_name TEXT NOT NULL,
            object_id TEXT NULL,
            version INTEGER NOT NULL,
            updated_at INTEGER NOT NULL,
            PRIMARY KEY (repository, ref_name));
        CREATE TABLE IF NOT EXISTS baselines (repository TEXT PRIMARY KEY, last_polled INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS repository_checks (repository TEXT PRIMARY KEY, last_checked INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS dedup (
            key TEXT PRIMARY KEY,
            owner TEXT NOT NULL,
            committed INTEGER NOT NULL,
            expires INTEGER NOT NULL);
        """;
}
