namespace FSTService.Sync.Subjects;

/// <summary>Subject format epoch and idempotent PostgreSQL schema.</summary>
public static class OfflineSubjectSchema
{
    public const int Epoch = 1;
    public const string WatermarkKey = "offline-subjects";
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS sync_offline_subject (
            subject_kind SMALLINT NOT NULL CHECK (subject_kind IN (0,1)), subject_id TEXT NOT NULL,
            epoch INTEGER NOT NULL, revision BIGINT NOT NULL, publication_id BIGINT NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('ready')), manifest_json JSONB NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL, PRIMARY KEY (subject_kind,subject_id));
        CREATE INDEX IF NOT EXISTS ix_sync_offline_subject_pub ON sync_offline_subject (publication_id);
        CREATE TABLE IF NOT EXISTS sync_offline_subject_queue (
            subject_kind SMALLINT NOT NULL CHECK (subject_kind IN (0,1)), subject_id TEXT NOT NULL,
            priority SMALLINT NOT NULL CHECK (priority IN (0,1)), enqueued_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (subject_kind,subject_id));
        CREATE INDEX IF NOT EXISTS ix_sync_offline_subject_queue_order
            ON sync_offline_subject_queue (priority ASC,enqueued_at ASC);
        INSERT INTO sync_offline_watermark (key,epoch,revision,updated_at)
        VALUES ('offline-subjects',1,0,now()) ON CONFLICT (key) DO NOTHING;
        """;
}
