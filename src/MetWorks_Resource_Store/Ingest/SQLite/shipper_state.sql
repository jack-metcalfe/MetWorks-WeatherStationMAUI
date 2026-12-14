CREATE TABLE IF NOT EXISTS shipper_state
(
    installation_id TEXT NOT NULL COLLATE NOCASE,
    [table] TEXT NOT NULL,
    last_shipped_rowid INTEGER NULL,
    last_acked_rowid INTEGER NULL,
    last_lossy_deleted_rowid INTEGER NULL,
    lossy_deleted_row_count INTEGER NOT NULL DEFAULT 0,
    last_lossy_delete_utc TEXT NULL,
    updated_utc_timestampz TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now')),
    PRIMARY KEY (installation_id, [table])
);

CREATE INDEX IF NOT EXISTS idx_shipper_state_table ON shipper_state
(
    [table]
);

-- Tracks the station_metadata table generation associated with each installation's
-- shipper_state watermarks. Shipping preparation records the current generation and
-- resets shipped/acked rowids on a change; the first observation of a legacy table
-- preserves existing watermarks. Acknowledgements advance them only if both the
-- table's current generation and this recorded generation match the shipped batch.
CREATE TABLE IF NOT EXISTS [station_metadata_shipper_generation]
(
    [installation_id] TEXT PRIMARY KEY COLLATE NOCASE,
    [generation] TEXT NOT NULL
);
