using MetWorks.Data.Sqlite;
using MetWorks.Interfaces;
using MetWorks.Persistence.StationMetadata;

namespace MetWorks.Persistence.StreamShipping;

internal static class StationMetadataShippingGeneration
{
    internal static async Task<string?> PrepareAsync(
        ISqliteDatabase database,
        IStationMetadataDatabaseReadiness readiness,
        string installationId,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        bool needsReadiness;
        await using (var probe = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false))
        {
            var tableExists = await probe.ScalarAsync<long>(
                "SELECT COUNT(*) FROM [sqlite_master] WHERE [type] = 'table' AND [name] = 'station_metadata' COLLATE NOCASE;",
                null, cancellationToken).ConfigureAwait(false);
            if (tableExists == 0)
                return null;

            var generationExists = await probe.ScalarAsync<long>(
                "SELECT COUNT(*) FROM [sqlite_master] WHERE [type] = 'table' AND [name] = 'station_metadata_generation' COLLATE NOCASE;",
                null, cancellationToken).ConfigureAwait(false);
            if (generationExists != 0)
                generationExists = await probe.ScalarAsync<long>(
                    "SELECT COUNT(*) FROM [station_metadata_generation] WHERE [id] = 1;",
                    null, cancellationToken).ConfigureAwait(false);
            needsReadiness = generationExists == 0;
        }

        if (needsReadiness)
            await readiness.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);

        string? generation = null;
        var reset = false;
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteInTransactionAsync(async (transaction, ct) =>
        {
            var tableExists = await transaction.ScalarAsync<long>(
                "SELECT COUNT(*) FROM [sqlite_master] WHERE [type] = 'table' AND [name] = 'station_metadata' COLLATE NOCASE;",
                null, ct).ConfigureAwait(false);
            if (tableExists == 0)
                return;

            var rows = await transaction.QueryAsync(
                "SELECT [generation], [legacy] FROM [station_metadata_generation] WHERE [id] = 1;", null,
                row =>
                {
                    if (!row.TryGetString("generation", out var value) || string.IsNullOrWhiteSpace(value))
                        throw new InvalidOperationException("Station metadata generation is invalid.");
                    if (!row.TryGetInt64("legacy", out var legacy))
                        throw new InvalidOperationException("Station metadata generation migration state is invalid.");
                    return (Generation: value, Legacy: legacy != 0);
                }, ct).ConfigureAwait(false);
            if (rows.Count != 1)
                throw new InvalidOperationException("Station metadata generation is missing.");

            var current = rows[0];
            var previous = await transaction.ScalarAsync<string>(
                "SELECT [generation] FROM [station_metadata_shipper_generation] WHERE [installation_id] = $installation_id;",
                [new DbParam("$installation_id", installationId)], ct).ConfigureAwait(false);

            if (previous != current.Generation && (previous is not null || !current.Legacy))
            {
                reset = await transaction.ExecuteAsync("""
UPDATE [shipper_state] SET [last_shipped_rowid] = 0, [last_acked_rowid] = 0,
    [updated_utc_timestampz] = strftime('%Y-%m-%dT%H:%M:%fZ','now')
WHERE [installation_id] = $installation_id AND [table] = 'station_metadata';
""", [new DbParam("$installation_id", installationId)], ct).ConfigureAwait(false) > 0;
            }

            await transaction.ExecuteAsync("""
INSERT INTO [station_metadata_shipper_generation] ([installation_id], [generation])
VALUES ($installation_id, $generation)
ON CONFLICT ([installation_id]) DO UPDATE SET [generation] = excluded.[generation];
""", [new DbParam("$installation_id", installationId), new DbParam("$generation", current.Generation)], ct).ConfigureAwait(false);
            generation = current.Generation;
        }, cancellationToken).ConfigureAwait(false);
        if (reset)
            logger.Warning("Station metadata shipping progress was reset because the table generation changed; previously lost rows cannot be recovered.");
        return generation;
    }

    internal static async Task<bool> TryAcknowledgeAsync(
        ISqliteDatabase database,
        string installationId,
        string generation,
        long lastShippedRowId,
        long lastAckedRowId,
        CancellationToken cancellationToken)
    {
        await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var changed = await session.ExecuteAsync("""
INSERT INTO [shipper_state] ([installation_id], [table], [last_shipped_rowid], [last_acked_rowid])
SELECT $installation_id, 'station_metadata', $last_shipped_rowid, $last_acked_rowid
WHERE EXISTS (SELECT 1 FROM [sqlite_master] WHERE [type] = 'table' AND [name] = 'station_metadata' COLLATE NOCASE)
  AND EXISTS (SELECT 1 FROM [station_metadata_generation] WHERE [id] = 1 AND [generation] = $generation)
  AND EXISTS (SELECT 1 FROM [station_metadata_shipper_generation] WHERE [installation_id] = $installation_id AND [generation] = $generation)
ON CONFLICT ([installation_id], [table]) DO UPDATE SET
    [last_shipped_rowid] = MAX(COALESCE([last_shipped_rowid], 0), excluded.[last_shipped_rowid]),
    [last_acked_rowid] = MAX(COALESCE([last_acked_rowid], 0), excluded.[last_acked_rowid]),
    [updated_utc_timestampz] = strftime('%Y-%m-%dT%H:%M:%fZ','now');
""", [
            new DbParam("$installation_id", installationId),
            new DbParam("$generation", generation),
            new DbParam("$last_shipped_rowid", lastShippedRowId),
            new DbParam("$last_acked_rowid", lastAckedRowId),
        ], cancellationToken).ConfigureAwait(false);
        return changed != 0;
    }
}
