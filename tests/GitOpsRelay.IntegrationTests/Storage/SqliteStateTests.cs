using GitOpsRelay.Storage.Sqlite;

namespace GitOpsRelay.IntegrationTests;

public sealed class SqliteStateTests
{
    [Fact]
    public Task SnapshotStoreKeepsStateAcrossRestarts() =>
        TestSqlite.WithDatabaseAsync(path => StateStoreContract.SnapshotStoreAsync(
            () => new SqliteRefSnapshotStore(new SqliteDatabase(path))));

    [Fact]
    public Task DeduplicatorDistinguishesInFlightFromCommittedAndFencesExpiredOwners() =>
        TestSqlite.WithDatabaseAsync(path => StateStoreContract.DeduplicatorAsync(
            clock => new SqliteSignalDeduplicator(new SqliteDatabase(path), clock)));
}
