CREATE TABLE IF NOT EXISTS [station_metadata]
(
    id TEXT PRIMARY KEY,
    application_received_utc_timestampz TEXT NOT NULL,
    database_received_utc_timestampz TEXT DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    station_id INTEGER NOT NULL,
    station_name TEXT NULL,
    tempest_device_name TEXT NULL,
    latitude REAL NULL,
    longitude REAL NULL,
    elevation_meters REAL NULL,
    json_document_original TEXT NOT NULL,
    json_document_original_json AS (json(json_document_original)) STORED,
    installation_id TEXT NOT NULL COLLATE NOCASE
);

CREATE INDEX IF NOT EXISTS idx_station_metadata_station_id ON station_metadata(station_id);
CREATE INDEX IF NOT EXISTS idx_station_metadata_installation_id ON station_metadata(installation_id);
CREATE INDEX IF NOT EXISTS idx_station_metadata_application_received ON station_metadata(application_received_utc_timestampz);

-- StationMetadataDatabaseReadiness inserts or updates the singleton in the schema transaction.
CREATE TABLE IF NOT EXISTS [station_metadata_generation]
(
    [id] INTEGER PRIMARY KEY CHECK ([id] = 1),
    [generation] TEXT NOT NULL,
    [legacy] INTEGER NOT NULL CHECK ([legacy] IN (0, 1))
);
