using MetWorks.Data.Sqlite;
using MetWorks.Interfaces;

namespace MetWorks.Persistence.StationMetadata;

internal static class StationMetadataSchemaRecovery
{
    internal static async Task TryCreateIfMissingAsync(
        ISqliteDatabase sqliteDatabase,
        IStationMetadataDatabaseReadiness readiness,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            long exists;
            await using (var session = await sqliteDatabase.OpenSessionAsync(cancellationToken).ConfigureAwait(false))
            {
                exists = await session.ScalarAsync<long>(
                    "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name COLLATE NOCASE;",
                    [new DbParam("$name", "station_metadata")],
                    cancellationToken).ConfigureAwait(false);
            }

            if (exists != 0)
                return;

            logger.Warning("Station metadata table is missing; attempting schema creation after the failed operation.");
            await readiness.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            logger.Information("Station metadata schema creation succeeded; shipping progress will be reconciled before the next batch.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.Error("Failed to check or create the station metadata schema after a failed operation.", exception);
        }
    }
}
