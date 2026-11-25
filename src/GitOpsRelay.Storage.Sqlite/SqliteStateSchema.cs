namespace GitOpsRelay.Storage.Sqlite;

internal static class SqliteStateSchema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS ref_snapshots (
            repository TEXT NOT NULL,
            ref_name TEXT NOT NULL,
            object_id TEXT NULL,
            version INTEGER NOT NULL,
            PRIMARY KEY (repository, ref_name));
        CREATE TABLE IF NOT EXISTS baselines (repository TEXT PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS dedup (
            key TEXT PRIMARY KEY,
            owner TEXT NOT NULL,
            committed INTEGER NOT NULL,
            expires INTEGER NOT NULL);
        """;
}
