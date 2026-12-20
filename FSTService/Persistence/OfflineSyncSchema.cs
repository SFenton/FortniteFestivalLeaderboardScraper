namespace FSTService.Persistence;

/// <summary>Idempotent schema owned by the global offline synchronization worker.</summary>
internal static class OfflineSyncSchema
{
    internal const string Sql = """
        CREATE TABLE IF NOT EXISTS sync_offline_state (
            id BOOLEAN PRIMARY KEY DEFAULT TRUE CHECK (id),
            ledger_epoch INTEGER NOT NULL CHECK (ledger_epoch >= 1),
            dir_epoch INTEGER NOT NULL DEFAULT 1 CHECK (dir_epoch >= 1),
            format_version INTEGER NOT NULL DEFAULT 1,
            profiles_publication_id BIGINT NULL, profiles_dir_epoch INTEGER NULL,
            profiles_built_at TIMESTAMPTZ NULL, last_build_publication_id BIGINT NULL,
            last_build_fingerprint TEXT NULL, dead_ordinal_ratio REAL NULL,
            updated_at TIMESTAMPTZ NOT NULL DEFAULT now());
        INSERT INTO sync_offline_state (id, ledger_epoch, updated_at)
        VALUES (TRUE, GREATEST(1, (EXTRACT(EPOCH FROM clock_timestamp())::bigint - 1700000000)::int), now())
        ON CONFLICT (id) DO NOTHING;
        CREATE TABLE IF NOT EXISTS sync_offline_ordinal (
            kind SMALLINT NOT NULL CHECK (kind IN (0, 1)), external_id TEXT NOT NULL,
            ordinal INTEGER NOT NULL CHECK (ordinal >= 0), epoch INTEGER NOT NULL CHECK (epoch >= 1),
            PRIMARY KEY (kind, external_id), UNIQUE (kind, epoch, ordinal));
        CREATE INDEX IF NOT EXISTS ix_sync_offline_ordinal_kind_epoch_ord
            ON sync_offline_ordinal (kind, epoch, ordinal DESC);
        CREATE TABLE IF NOT EXISTS sync_offline_manifest (
            domain TEXT PRIMARY KEY CHECK (domain IN ('offline-meta','offline-dir','offline-boards',
                'offline-bandboards','offline-rankings','offline-profiles')),
            epoch INTEGER NOT NULL CHECK (epoch >= 1), revision BIGINT NOT NULL CHECK (revision >= 1),
            publication_id BIGINT NOT NULL, dir_epoch INTEGER NOT NULL CHECK (dir_epoch >= 1),
            shards_json JSONB NOT NULL, updated_at TIMESTAMPTZ NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS sync_offline_ledger (
            domain TEXT NOT NULL, epoch INTEGER NOT NULL CHECK (epoch >= 1),
            revision BIGINT NOT NULL CHECK (revision >= 1), publication_id BIGINT NOT NULL,
            dir_epoch INTEGER NOT NULL CHECK (dir_epoch >= 1), manifest_json JSONB NOT NULL,
            created_at TIMESTAMPTZ NOT NULL DEFAULT now(), PRIMARY KEY (domain, epoch, revision));
        CREATE TABLE IF NOT EXISTS sync_offline_blob (
            sha256 CHAR(64) PRIMARY KEY CHECK (sha256 ~ '^[0-9a-f]{64}$'),
            domain TEXT NOT NULL, shard_key TEXT NOT NULL, dir_epoch INTEGER NOT NULL DEFAULT 1,
            cols_sha256 CHAR(64) NOT NULL, wire_bytes INTEGER NOT NULL CHECK (wire_bytes BETWEEN 1 AND 4194304),
            raw_bytes INTEGER NOT NULL CHECK (raw_bytes BETWEEN 1 AND 16777216),
            rows INTEGER NOT NULL CHECK (rows >= 0), created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
            unreferenced_since TIMESTAMPTZ NULL);
        CREATE INDEX IF NOT EXISTS ix_sync_offline_blob_unreferenced
            ON sync_offline_blob (unreferenced_since) WHERE unreferenced_since IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_sync_offline_blob_domain_key ON sync_offline_blob (domain, shard_key);
        CREATE TABLE IF NOT EXISTS sync_offline_watermark (
            key TEXT PRIMARY KEY, epoch INTEGER NOT NULL CHECK (epoch >= 1),
            revision BIGINT NOT NULL CHECK (revision >= 0), updated_at TIMESTAMPTZ NOT NULL DEFAULT now());
        INSERT INTO sync_offline_watermark (key, epoch, revision, updated_at)
        SELECT 'offline-global', ledger_epoch, 0, now() FROM sync_offline_state WHERE id = TRUE
        ON CONFLICT (key) DO NOTHING;
        """;
}
