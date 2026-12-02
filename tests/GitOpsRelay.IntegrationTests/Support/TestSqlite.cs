using Microsoft.Data.Sqlite;

namespace GitOpsRelay.IntegrationTests;

/// <summary>Temporary SQLite database files.</summary>
internal static class TestSqlite
{
    public static string NewPath() => Path.Combine(AppContext.BaseDirectory, $"test-{Guid.NewGuid():N}.db");

    /// <summary>Deletes a database and its WAL files, releasing pooled connections first.</summary>
    public static void Delete(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            File.Delete(file);
    }

    public static async Task WithDatabaseAsync(Func<string, Task> test)
    {
        var path = NewPath();
        try { await test(path); }
        finally { Delete(path); }
    }
}
