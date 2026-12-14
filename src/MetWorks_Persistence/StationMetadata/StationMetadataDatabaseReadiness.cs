namespace MetWorks.Persistence.StationMetadata;

public sealed class StationMetadataDatabaseReadiness : IStationMetadataDatabaseReadiness
{
    ISqliteDatabase? _sqliteDatabase;

    public StationMetadataDatabaseReadiness()
    {
    }

    public Task<bool> InitializeAsync(
        ISqliteDatabase sqliteDatabase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sqliteDatabase);

        _sqliteDatabase = sqliteDatabase;
        return Task.FromResult(true);
    }

    ISqliteDatabase GetInitializedSqliteDatabase()
    {
        var sqliteDatabase = _sqliteDatabase;
        if (sqliteDatabase is null)
            throw new InvalidOperationException("StationMetadataDatabaseReadiness is not initialized (sqliteDatabase).");

        return sqliteDatabase;
    }

    public async Task EnsureReadyAsync(CancellationToken cancellationToken)
    {
        var sqlScripts = StationMetadataSqlScripts.GetAll();
        await using var session = await GetInitializedSqliteDatabase().OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteInTransactionAsync(async (transaction, ct) =>
        {
            var existed = await transaction.ScalarAsync<long>(
                "SELECT COUNT(*) FROM [sqlite_master] WHERE [type] = 'table' AND [name] = 'station_metadata' COLLATE NOCASE;",
                null, ct).ConfigureAwait(false);

            foreach (var script in sqlScripts)
                await transaction.ExecuteAsync(script.Sql, null, ct).ConfigureAwait(false);

            // A new table needs a new generation; external drop-and-recreate bypasses this tracking.
            if (existed == 0)
            {
                await transaction.ExecuteAsync("""
INSERT INTO [station_metadata_generation] ([id], [generation], [legacy]) VALUES (1, $generation, 0)
ON CONFLICT ([id]) DO UPDATE SET [generation] = excluded.[generation], [legacy] = 0;
""", [new DbParam("$generation", Guid.NewGuid().ToString("D"))], ct).ConfigureAwait(false);
            }
            else
            {
                await transaction.ExecuteAsync("""
INSERT OR IGNORE INTO [station_metadata_generation] ([id], [generation], [legacy]) VALUES (1, $generation, 1);
""", [new DbParam("$generation", Guid.NewGuid().ToString("D"))], ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}
