using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Sync.Subjects;

/// <summary>Reconciles durable registrations and publication changes in FullWorker.</summary>
public sealed class OfflineSubjectReconciler(NpgsqlDataSource source, IMetaDatabase meta, OfflineSubjectDeferralTracker deferrals,
    BackgroundWorkCoordinator background, IOptions<OfflineSubjectSyncOptions> options, ILogger<OfflineSubjectReconciler> log,
    TimeProvider? time = null, StartupInitializer? startup = null, Func<CancellationToken, Task>? waitForReady = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var ready = waitForReady ?? (startup is not null ? startup.WaitForReadyAsync : null);
        if (ready is not null)
        {
            try { await ready(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
        var clock = time ?? TimeProvider.System; var next = DateTimeOffset.MinValue;
        long? prior = null; PublicReadFreezeState? priorFreeze = null; var refresh = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = clock.GetUtcNow();
                var pub = meta.GetPublicationPointerState().CurrentPublicationId;
                var freeze = meta.GetPublicReadFreezeState();
                if (RequiresRefresh(priorFreeze, freeze, prior, pub)) refresh = true;
                if (pub.HasValue) deferrals.Advance(pub.Value);
                if (now >= next || pub != prior || refresh)
                {
                    if (!background.ScrapeRunning && !freeze.IsFrozen && pub.HasValue)
                    {
                        if (await ReconcileAsync(pub.Value, refresh, ct))
                        {
                            refresh = false;
                            next = now + options.Value.ReconcileInterval;
                        }
                    }
                    else if (freeze.IsFrozen || !pub.HasValue)
                    {
                        next = now + options.Value.ReconcileInterval;
                    }
                }
                prior = pub; priorFreeze = freeze;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (background.ScrapeRunning) { }
            catch (Exception exception) { log.LogWarning(exception, "Subject reconciliation failed."); }
            try { await Task.Delay(options.Value.PointerInterval, clock, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    internal static bool RequiresRefresh(PublicReadFreezeState? priorFreeze, PublicReadFreezeState freeze, long? priorPublication, long? publication) =>
        !freeze.IsFrozen && (priorFreeze?.RequiresSamePublicationRefreshOnRelease == true
            || priorPublication.HasValue && priorPublication == publication && priorFreeze?.StateUpdatedAtUtc is not null
                && priorFreeze.StateUpdatedAtUtc != freeze.StateUpdatedAtUtc);

    public Task<bool> ReconcileAsync(long publication, bool refresh, CancellationToken ct) =>
        ReconcileAsync(publication, refresh, ct, null);

    internal async Task<bool> ReconcileAsync(long publication, bool refresh, CancellationToken ct, Func<CancellationToken, Task>? work)
    {
        ct.ThrowIfCancellationRequested();
        if (!background.TryBeginBackgroundOperation(out var operation)) return false;
        using (operation)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, background.BackgroundToken))
        {
            if (work is not null) { await work(linked.Token); return true; }
            await ReconcileCoreAsync(publication, refresh, linked.Token);
            return true;
        }
    }

    private async Task ReconcileCoreAsync(long publication, bool refresh, CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var bump = new NpgsqlCommand("""
            UPDATE sync_offline_watermark SET epoch=@epoch,revision=revision+1,updated_at=now()
            WHERE key='offline-subjects' AND epoch<@epoch
            """, conn, tx))
        { bump.Parameters.AddWithValue("epoch", OfflineSubjectSchema.Epoch); await bump.ExecuteNonQueryAsync(ct); }
        await using (var cmd = new NpgsqlCommand("""
            SELECT 0::smallint,account_id FROM registered_users WHERE account_id ~ '^[0-9a-f]{32}$'
            UNION SELECT 1::smallint,band_id FROM registered_bands
            UNION SELECT subject_kind,subject_id FROM sync_offline_subject
            """, conn, tx))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            var candidates = new List<OfflineSubjectKey>();
            while (await reader.ReadAsync(ct)) candidates.Add(new(reader.GetInt16(0), reader.GetString(1)));
            await reader.CloseAsync();
            foreach (var subject in candidates)
            {
                if (deferrals.IsDeferred(subject, publication)) continue;
                await using var enqueue = new NpgsqlCommand("""
                    INSERT INTO sync_offline_subject_queue(subject_kind,subject_id,priority,enqueued_at)
                    SELECT @kind,@id,CASE WHEN s.subject_id IS NULL THEN 0 ELSE 1 END,clock_timestamp()
                    FROM (SELECT 1) one LEFT JOIN sync_offline_subject s ON s.subject_kind=@kind AND s.subject_id=@id
                    WHERE (s.subject_id IS NULL AND ((@kind=0 AND EXISTS(SELECT 1 FROM registered_users u WHERE u.account_id=@id))
                      OR (@kind=1 AND EXISTS(SELECT 1 FROM registered_bands b WHERE b.band_id=@id))))
                      OR (s.subject_id IS NOT NULL AND (s.publication_id<>@pub OR s.epoch<>@epoch OR @refresh))
                    ON CONFLICT(subject_kind,subject_id) DO NOTHING
                    """, conn, tx);
                enqueue.Parameters.AddWithValue("kind", subject.Kind); enqueue.Parameters.AddWithValue("id", subject.Id);
                enqueue.Parameters.AddWithValue("pub", publication); enqueue.Parameters.AddWithValue("epoch", OfflineSubjectSchema.Epoch);
                enqueue.Parameters.AddWithValue("refresh", refresh);
                await enqueue.ExecuteNonQueryAsync(ct);
            }
        }
        await OfflineSubjectSql.CleanupUnregisteredAsync(conn, tx, null, ct);
        await tx.CommitAsync(ct);
    }
}
