using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Text.Json;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace FSTService.Sync.Subjects;

/// <summary>Dedicated advisory-lock worker for publication-pinned subject builds.</summary>
public sealed class OfflineSubjectSyncWorker(NpgsqlDataSource source, OfflineSubjectArtifactBuilder builder, IOfflineShardBlobStore store,
    IMetaDatabase meta, OfflineSubjectDeferralTracker deferrals, BackgroundWorkCoordinator background, IOptions<OfflineSubjectSyncOptions> options,
    ILogger<OfflineSubjectSyncWorker> log, TimeProvider? time = null, PostgresUnpooledConnectionFactory? unpooled = null,
    StartupInitializer? startup = null, Func<CancellationToken, Task>? waitForReady = null) : BackgroundService
{
    internal const string WorkerLockSql = "SELECT pg_try_advisory_lock(hashtextextended('fst.offline-subject-worker',0))";
    internal const string WorkerLockHeldSql = """
        SELECT 1 FROM pg_locks
        WHERE locktype='advisory' AND objsubid=1 AND granted AND pid=@leasePid
          AND ((classid::bigint << 32) | objid::bigint) = hashtextextended('fst.offline-subject-worker',0)
        """;
    private readonly ConcurrentDictionary<(short, string), DateTimeOffset> _backoff = new();
    private readonly ConcurrentDictionary<(short, string), int> _failures = new();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var ready = waitForReady ?? (startup is not null ? startup.WaitForReadyAsync : null);
        if (ready is not null)
        {
            try { await ready(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        }
        var clock = time ?? TimeProvider.System;
        while (!ct.IsCancellationRequested)
        {
            if (background.ScrapeRunning)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(2), clock, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                continue;
            }
            NpgsqlConnection? lease = null;
            using var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            void OnLeaseStateChange(object _, StateChangeEventArgs args)
            {
                if (args.CurrentState == ConnectionState.Open) return;
                try { leaseCts.Cancel(); } catch (ObjectDisposedException) { }
            }
            try
            {
                lease = CreateWorkerConnection(source, unpooled);
                await lease.OpenAsync(ct);
                await using (var lockCmd = new NpgsqlCommand(WorkerLockSql, lease))
                    if (await lockCmd.ExecuteScalarAsync(ct) is not true) { await lease.DisposeAsync(); lease = null; await Task.Delay(TimeSpan.FromSeconds(5), clock, ct); continue; }
                var leasePid = lease.ProcessID;
                lease.StateChange += OnLeaseStateChange;
                if (lease.State != ConnectionState.Open) leaseCts.Cancel();
                using var semaphore = new SemaphoreSlim(Concurrency(options.Value.MaxConcurrency));
                while (!leaseCts.IsCancellationRequested)
                {
                    if (lease.State != ConnectionState.Open) { leaseCts.Cancel(); break; }
                    if (background.ScrapeRunning)
                    { await Task.Delay(TimeSpan.FromSeconds(2), clock, leaseCts.Token); continue; }
                    var freeze = meta.GetPublicReadFreezeState();
                    var publication = freeze.IsFrozen ? null : meta.GetPublicationPointerState().CurrentPublicationId;
                    if (!publication.HasValue)
                    { await Task.Delay(TimeSpan.FromSeconds(2), clock, leaseCts.Token); continue; }
                    var batchSw = Stopwatch.StartNew();
                    var batch = await ClaimAsync(lease, leaseCts.Token);
                    var tasks = batch.Select(async item =>
                    {
                        await semaphore.WaitAsync(leaseCts.Token);
                        var subjectSw = Stopwatch.StartNew();
                        try
                        {
                            var progressed = await ProcessAsync(item, leaseCts.Token, leaseBackendPid: leasePid, onLeaseLost: leaseCts.Cancel);
                            return (Progressed: progressed, ElapsedMs: subjectSw.Elapsed.TotalMilliseconds);
                        }
                        finally { semaphore.Release(); }
                    });
                    var progress = await Task.WhenAll(tasks);
                    if (batch.Length > 0)
                    {
                        log.LogInformation(
                            "Offline subject batch: publication={PublicationId} claimed={Claimed} progressed={Progressed} elapsedMs={ElapsedMs:N1} slowestSubjectMs={SlowestSubjectMs:N1}",
                            publication.Value,
                            batch.Length,
                            progress.Count(result => result.Progressed),
                            batchSw.Elapsed.TotalMilliseconds,
                            progress.Max(result => result.ElapsedMs));
                    }
                    if (batch.Length == 0 || !progress.Any(result => result.Progressed))
                        await Task.Delay(TimeSpan.FromSeconds(2), clock, leaseCts.Token);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (leaseCts.IsCancellationRequested || background.ScrapeRunning) { }
            catch (Exception exception) { log.LogWarning(exception, "Subject worker disconnected or failed."); }
            finally
            {
                if (lease is not null)
                {
                    lease.StateChange -= OnLeaseStateChange;
                    await lease.DisposeAsync();
                }
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), clock, ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    internal static NpgsqlConnection CreateWorkerConnection(NpgsqlDataSource source, PostgresUnpooledConnectionFactory? unpooled = null) =>
        OfflineAdvisoryConnections.Create(source, unpooled, "fstworker-offline-subject-worker");

    internal async Task<OfflineSubjectQueueItem[]> ClaimAsync(NpgsqlConnection lease, CancellationToken ct)
    {
        var skipped = BackedOffPairs((time ?? TimeProvider.System).GetUtcNow());
        await using var cmd = new NpgsqlCommand("""
            SELECT subject_kind,subject_id,priority,enqueued_at FROM sync_offline_subject_queue
            WHERE NOT EXISTS (SELECT 1 FROM unnest(@skipKinds::smallint[],@skipIds::text[]) s(k,id) WHERE s.k=subject_kind AND s.id=subject_id)
            ORDER BY priority,enqueued_at LIMIT @limit
            """, lease);
        cmd.Parameters.AddWithValue("limit", Math.Clamp(options.Value.BatchSize, 1, 32));
        cmd.Parameters.AddWithValue("skipKinds", skipped.Select(pair => pair.Item1).ToArray());
        cmd.Parameters.AddWithValue("skipIds", skipped.Select(pair => pair.Item2).ToArray());
        var items = new List<OfflineSubjectQueueItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add(new(new(reader.GetInt16(0), reader.GetString(1)), reader.GetInt16(2), reader.GetFieldValue<DateTimeOffset>(3)));
        return items.ToArray();
    }

    internal static int Concurrency(int configured) => Math.Clamp(configured, 1, 4);
    internal (short Kind, string Id)[] BackedOffPairs(DateTimeOffset now)
    {
        foreach (var pair in _backoff) if (now >= pair.Value) _backoff.TryRemove(pair.Key, out _);
        return _backoff.Where(pair => now < pair.Value).Select(pair => pair.Key).ToArray();
    }
    private void ClearBackoff((short, string) key)
    {
        _backoff.TryRemove(key, out _);
        _failures.TryRemove(key, out _);
    }

    internal async Task<bool> ProcessAsync(OfflineSubjectQueueItem item, CancellationToken ct, Func<CancellationToken, Task>? beforePublicationCheck = null, int? leaseBackendPid = null, Action? onLeaseLost = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!background.TryBeginBackgroundOperation(out var operation)) return false;
        using (operation)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, background.BackgroundToken))
            return await ProcessItemAsync(item, linked.Token, beforePublicationCheck, leaseBackendPid, onLeaseLost);
    }

    private async Task<bool> ProcessItemAsync(OfflineSubjectQueueItem item, CancellationToken ct, Func<CancellationToken, Task>? beforePublicationCheck, int? leaseBackendPid, Action? onLeaseLost)
    {
        var key = (item.Key.Kind, item.Key.Id);
        if (_backoff.TryGetValue(key, out var retry) && (time ?? TimeProvider.System).GetUtcNow() < retry) return false;
        try
        {
            if (meta.GetPublicReadFreezeState().IsFrozen || !meta.GetPublicationPointerState().CurrentPublicationId.HasValue) return false;
            var build = builder.Build(item.Key, ct);
            if (build.Status == OfflineSubjectArtifactBuilder.PointerMoved) return false;
            if (build.Status == OfflineSubjectArtifactBuilder.NotRegistered) { await CleanupAsync(item.Key, ct); ClearBackoff(key); return true; }
            if (build.Status == OfflineSubjectArtifactBuilder.SourceNotPublished)
            {
                if (!await ConsumeAsync(item, ct, leaseBackendPid, onLeaseLost)) return false;
                if (build.Publication.HasValue) deferrals.Defer(item.Key, build.Publication.Value);
                ClearBackoff(key); return true;
            }
            await using var writeLease = await store.AcquireSharedWriteLeaseAsync(ct);
            var shards = new List<OfflineSubjectShard>();
            foreach (var artifact in build.Artifacts)
            {
                ct.ThrowIfCancellationRequested();
                var blob = await store.WriteRawFstcAsync(artifact.Json, ct);
                shards.Add(new(artifact.Key, blob.Sha256, blob.WireBytes, blob.RawBytes, artifact.Rows, 0));
            }
            if (!await CommitAsync(item, build.Publication!.Value, build.StartFreeze, shards, ct, beforePublicationCheck, leaseBackendPid, onLeaseLost)) return false;
            deferrals.Clear(item.Key); ClearBackoff(key);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            var failures = _failures.AddOrUpdate(key, 1, (_, prior) => Math.Min(prior + 1, 6));
            var delay = TimeSpan.FromSeconds(Math.Min(1800, 60 * Math.Pow(2, Math.Min(failures - 1, 5))));
            _backoff[key] = (time ?? TimeProvider.System).GetUtcNow() + delay;
            log.LogWarning(exception, "Subject {Subject} build failed.", item.Key.WireKey);
            return false;
        }
    }

    internal async Task<bool> CommitAsync(OfflineSubjectQueueItem item, long publication, DateTimeOffset? startFreeze, List<OfflineSubjectShard> shards,
        CancellationToken ct, Func<CancellationToken, Task>? beforePublicationCheck = null, int? leaseBackendPid = null, Action? onLeaseLost = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!background.TryBeginBackgroundOperation(out var operation)) return false;
        using (operation)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, background.BackgroundToken))
            return await CommitItemAsync(item, publication, startFreeze, shards, linked.Token, beforePublicationCheck, leaseBackendPid, onLeaseLost);
    }

    private async Task<bool> CommitItemAsync(OfflineSubjectQueueItem item, long publication, DateTimeOffset? startFreeze, List<OfflineSubjectShard> shards,
        CancellationToken ct, Func<CancellationToken, Task>? beforePublicationCheck, int? leaseBackendPid, Action? onLeaseLost)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await CommitOnceAsync(item, publication, startFreeze, shards, ct, beforePublicationCheck, leaseBackendPid, onLeaseLost); }
            catch (PostgresException ex) when (attempt < 3 && ex.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure)
            { await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), ct); }
        }
    }

    private async Task<bool> CommitOnceAsync(OfflineSubjectQueueItem item, long publication, DateTimeOffset? startFreeze,
        List<OfflineSubjectShard> shards, CancellationToken ct, Func<CancellationToken, Task>? beforePublicationCheck, int? leaseBackendPid, Action? onLeaseLost)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var registration = item.Key.Kind == 0
            ? "SELECT 1 FROM registered_users WHERE account_id=@id FOR KEY SHARE"
            : "SELECT 1 FROM registered_bands WHERE band_id=@id FOR KEY SHARE";
        await using (var cmd = new NpgsqlCommand(registration, conn, tx))
        {
            cmd.Parameters.AddWithValue("id", item.Key.Id);
            if (await cmd.ExecuteScalarAsync(ct) is null) { await tx.RollbackAsync(ct); await CleanupAsync(item.Key, ct); return true; }
        }
        await using (var watermarkLock = new NpgsqlCommand("SELECT epoch FROM sync_offline_watermark WHERE key='offline-subjects' FOR UPDATE", conn, tx))
            await watermarkLock.ExecuteScalarAsync(ct);
        // Fence against a replacement worker committing the claimed queue entry after advisory-lock loss.
        if (leaseBackendPid.HasValue)
        {
            await using var held = new NpgsqlCommand(WorkerLockHeldSql, conn, tx);
            held.Parameters.AddWithValue("leasePid", leaseBackendPid.Value);
            if (await held.ExecuteScalarAsync(ct) is null) { onLeaseLost?.Invoke(); await tx.RollbackAsync(ct); return false; }
        }
        await using (var claimCmd = new NpgsqlCommand("DELETE FROM sync_offline_subject_queue WHERE subject_kind=@kind AND subject_id=@id AND enqueued_at=@claimed", conn, tx))
        {
            claimCmd.Parameters.AddWithValue("kind", item.Key.Kind); claimCmd.Parameters.AddWithValue("id", item.Key.Id); claimCmd.Parameters.AddWithValue("claimed", item.EnqueuedAt);
            if (await claimCmd.ExecuteNonQueryAsync(ct) == 0) { await tx.RollbackAsync(ct); return false; }
        }
        OfflineSubjectManifest? previous = null; long? oldPublication = null; int? oldEpoch = null;
        await using (var cmd = new NpgsqlCommand("SELECT epoch,publication_id,manifest_json::text FROM sync_offline_subject WHERE subject_kind=@kind AND subject_id=@id FOR UPDATE", conn, tx))
        {
            cmd.Parameters.AddWithValue("kind", item.Key.Kind); cmd.Parameters.AddWithValue("id", item.Key.Id);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            { oldEpoch = reader.GetInt32(0); oldPublication = reader.GetInt64(1); previous = JsonSerializer.Deserialize<OfflineSubjectManifest>(reader.GetString(2), OfflineSubjectReadStore.JsonOptions); }
        }
        foreach (var shard in shards)
            if (!store.TryVerifyExists(shard.Sha256)) throw new IOException($"Offline subject shard disappeared: {shard.Sha256}");
        foreach (var shard in shards)
        {
            await using var blob = new NpgsqlCommand("""
                INSERT INTO sync_offline_blob(sha256,domain,shard_key,dir_epoch,cols_sha256,wire_bytes,raw_bytes,rows)
                VALUES(@sha,'offline-subjects',@key,1,@sha,@wire,@raw,@rows)
                ON CONFLICT(sha256) DO UPDATE SET unreferenced_since=NULL
                """, conn, tx);
            blob.Parameters.AddWithValue("sha", shard.Sha256); blob.Parameters.AddWithValue("key", shard.Key);
            blob.Parameters.AddWithValue("wire", shard.WireBytes); blob.Parameters.AddWithValue("raw", shard.RawBytes); blob.Parameters.AddWithValue("rows", shard.Rows);
            await blob.ExecuteNonQueryAsync(ct);
        }
        await store.MarkReferencedAsync(conn, tx, shards.Select(s => s.Sha256), ct);
        if (!OfflineSubjectManifestPolicy.Same(previous, shards.ToArray(), oldPublication, publication, oldEpoch))
        {
            int epoch; long revision;
            await using (var cmd = new NpgsqlCommand("UPDATE sync_offline_watermark SET revision=revision+1,updated_at=now() WHERE key='offline-subjects' RETURNING epoch,revision", conn, tx))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            { if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Missing subject watermark"); epoch = reader.GetInt32(0); revision = reader.GetInt64(1); }
            var manifest = OfflineSubjectManifestPolicy.Merge(previous, shards.ToArray(), revision);
            await using (var cmd = new NpgsqlCommand("""
                INSERT INTO sync_offline_subject(subject_kind,subject_id,epoch,revision,publication_id,status,manifest_json,updated_at)
                VALUES(@kind,@id,@epoch,@revision,@pub,'ready',@manifest::jsonb,now())
                ON CONFLICT(subject_kind,subject_id) DO UPDATE SET epoch=EXCLUDED.epoch,revision=EXCLUDED.revision,
                  publication_id=EXCLUDED.publication_id,status='ready',manifest_json=EXCLUDED.manifest_json,updated_at=now()
                """, conn, tx))
            {
                cmd.Parameters.AddWithValue("kind", item.Key.Kind); cmd.Parameters.AddWithValue("id", item.Key.Id);
                cmd.Parameters.AddWithValue("epoch", epoch); cmd.Parameters.AddWithValue("revision", revision);
                cmd.Parameters.AddWithValue("pub", publication); cmd.Parameters.AddWithValue("manifest", JsonSerializer.Serialize(manifest, OfflineSubjectReadStore.JsonOptions));
                await cmd.ExecuteNonQueryAsync(ct);
            }
            var replacedShas = previous?.Shards.Select(s => s.Sha256)
                .Except(shards.Select(s => s.Sha256), StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToArray() ?? [];
            if (replacedShas.Length > 0)
            {
                await using var cmd = new NpgsqlCommand(OfflineSubjectSql.MarkUnreferencedSql, conn, tx);
                cmd.Parameters.Add("candidates", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = replacedShas;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
        if (beforePublicationCheck is not null) await beforePublicationCheck(ct);
        if (!await OfflineSyncRepository.IsPublicationCurrentAsync(conn, tx, publication, startFreeze, ct) || !builder.IsPublicationCurrent(publication))
        { await tx.RollbackAsync(ct); return false; }
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<bool> ConsumeAsync(OfflineSubjectQueueItem item, CancellationToken ct, int? leaseBackendPid = null, Action? onLeaseLost = null)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (leaseBackendPid.HasValue)
        {
            await using var held = new NpgsqlCommand(WorkerLockHeldSql, conn, tx);
            held.Parameters.AddWithValue("leasePid", leaseBackendPid.Value);
            if (await held.ExecuteScalarAsync(ct) is null) { onLeaseLost?.Invoke(); await tx.RollbackAsync(ct); return false; }
        }
        await using var cmd = new NpgsqlCommand("DELETE FROM sync_offline_subject_queue WHERE subject_kind=@kind AND subject_id=@id AND enqueued_at=@claimed", conn, tx);
        cmd.Parameters.AddWithValue("kind", item.Key.Kind); cmd.Parameters.AddWithValue("id", item.Key.Id); cmd.Parameters.AddWithValue("claimed", item.EnqueuedAt);
        var removed = await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return removed > 0;
    }

    private async Task CleanupAsync(OfflineSubjectKey key, CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await OfflineSubjectSql.CleanupUnregisteredAsync(conn, tx, [key.Id], ct);
        await tx.CommitAsync(ct);
    }
}
