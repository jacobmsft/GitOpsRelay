using Microsoft.Data.Sqlite;

namespace GitOpsRelay.Storage.Sqlite;

/// <summary>
/// Opens connections to one local database file shared by the SQLite state store and queue.
/// Each caller passes the tables it needs; each schema runs once per instance. WAL mode lets
/// other local processes read while one writes, and the timeout makes a briefly locked
/// database wait instead of failing.
/// </summary>
public sealed class SqliteDatabase(string path)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        DefaultTimeout = 30
    }.ToString();

    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private readonly HashSet<string> _appliedSchemas = new(StringComparer.Ordinal);

    public async Task<SqliteConnection> OpenAsync(string schema, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await _schemaGate.WaitAsync(cancellationToken);
            try
            {
                if (!_appliedSchemas.Contains(schema))
                {
                    await using var command = connection.CreateCommand();
                    command.CommandText = "PRAGMA journal_mode = WAL;\n" + schema;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                    _appliedSchemas.Add(schema);
                }
            }
            finally { _schemaGate.Release(); }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
