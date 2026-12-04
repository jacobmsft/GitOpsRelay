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

    [Fact]
    public Task CleanupRemovesOnlyWhatNothingNeeds() =>
        TestSqlite.WithDatabaseAsync(path => StateStoreContract.CleanupAsync(clock =>
        {
            var database = new SqliteDatabase(path);
            return (new SqliteRefSnapshotStore(database), new SqliteSignalDeduplicator(database, clock),
                new SqliteStateCleanup(database, clock), new SqliteRepositoryActivity(database));
        }));

    [Fact]
    public Task ActivityListsSeededAndRecentlyChangedRepositories() =>
        TestSqlite.WithDatabaseAsync(path =>
        {
            var database = new SqliteDatabase(path);
            return StateStoreContract.RepositoryActivityAsync(new SqliteRefSnapshotStore(database),
                new SqliteRepositoryActivity(database));
        });
}
