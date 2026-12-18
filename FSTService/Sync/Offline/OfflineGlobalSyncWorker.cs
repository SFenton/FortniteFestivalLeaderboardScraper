using System.Threading.Channels;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Offline;

/// <summary>Full-worker publication builder and shared hourly 24-hour blob GC.</summary>
public sealed class OfflineGlobalSyncWorker(IMetaDatabase meta, OfflineSyncRepository repository, OfflineGlobalSyncBuilder builder,
    IOfflineShardBlobStore store, IEnumerable<IOfflineBlobReferenceSource> references, BackgroundWorkCoordinator background,
    IOptions<OfflineSyncOptions> options, ILogger<OfflineGlobalSyncWorker> log, TimeProvider? time = null)
    : BackgroundService, IOfflineGlobalSyncTrigger
{
    private readonly Channel<string> _signals=Channel.CreateUnbounded<string>();
    private int _dirtyGeneration;
    public void Request(string reason) => _signals.Writer.TryWrite(reason);

    internal static bool PublicationMatches(long? current,long pinned,PublicReadFreezeState freeze,DateTimeOffset? start,int generation,int dirtyGeneration) =>
        current==pinned && !freeze.IsFrozen && freeze.StateUpdatedAtUtc==start && generation==dirtyGeneration;

    internal static bool IsCorruptOrphan(OfflineBlobFile file,IReadOnlySet<string> live) =>
        !live.Contains(file.Sha256) && (file.Length<=0 || file.Length>Format.OfflineSyncLimits.MaxWireBytes);

    internal static DateTimeOffset? ComputeNextProfilesDue(DateTimeOffset? profilesBuiltAt, DateTimeOffset now, TimeSpan interval, bool rebuiltProfiles) =>
        rebuiltProfiles ? now + interval : (profilesBuiltAt.HasValue ? profilesBuiltAt.Value + interval : now);

    internal static bool IsProfilesRefreshDue(DateTimeOffset? nextProfilesDue, DateTimeOffset now) =>
        nextProfilesDue.HasValue && now >= nextProfilesDue.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock=time??TimeProvider.System; var nextGc=DateTimeOffset.MinValue; var nextReconcile=DateTimeOffset.MinValue;
        DateTimeOffset? nextProfilesDue=null;
        DateTimeOffset? priorFreeze=null; var priorFrozen=false; long? priorPublication=null;
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now=clock.GetUtcNow();
                var pointer=meta.GetPublicationPointerState(); var freeze=meta.GetPublicReadFreezeState();
                var changed=priorPublication!=pointer.CurrentPublicationId || (priorFrozen&&!freeze.IsFrozen) || (priorFreeze.HasValue&&freeze.StateUpdatedAtUtc!=priorFreeze&&!freeze.IsFrozen);
                if(freeze.IsFrozen || (priorFreeze.HasValue && freeze.StateUpdatedAtUtc!=priorFreeze)) Interlocked.Increment(ref _dirtyGeneration);
                priorFreeze=freeze.StateUpdatedAtUtc; priorFrozen=freeze.IsFrozen; priorPublication=pointer.CurrentPublicationId;
                if(changed) Request("publication-or-freeze");
                if(now>=nextReconcile) { Request("reconcile"); nextReconcile=now+options.Value.ReconcileInterval; }
                if(IsProfilesRefreshDue(nextProfilesDue,now)) { Request("profiles-due"); nextProfilesDue=null; }
                if(now>=nextGc)
                {
                    await SweepAsync(stoppingToken); nextGc=now+TimeSpan.FromHours(1);
                }
                if(!freeze.IsFrozen && pointer.CurrentPublicationId.HasValue && _signals.Reader.TryRead(out _))
                {
                    if(!background.TryBeginBackgroundOperation(out var operation)) { Request("paused"); }
                    else
                    {
                        using (operation)
                        {
                        using var linked=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken,background.BackgroundToken);
                        var generation=Volatile.Read(ref _dirtyGeneration);
                        var pinned=pointer.CurrentPublicationId.Value;
                        var state=await repository.ReadSnapshotAsync(linked.Token);
                        var profiles=state.State?.ProfilesBuiltAt is null || now-state.State.ProfilesBuiltAt.Value>=options.Value.ProfilesInterval;
                        var committed=await builder.BuildAsync(pinned,pointer.PublishedScrapeId,profiles,freeze.StateUpdatedAtUtc,generation,g=>Check(g,pinned,freeze.StateUpdatedAtUtc),linked.Token);
                        if(committed) nextProfilesDue=ComputeNextProfilesDue(state.State?.ProfilesBuiltAt,now,options.Value.ProfilesInterval,profiles);
                        else Request("retry");
                        }
                    }
                }
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
            catch(OperationCanceledException) { Request("paused"); }
            catch(Exception ex) { log.LogWarning(ex,"Global offline sync pass failed."); Request("retry"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5),clock,stoppingToken); }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
        }
        bool Check(int generation,long pinned,DateTimeOffset? startFreeze)
        {
            var pointer=meta.GetPublicationPointerState(); var freeze=meta.GetPublicReadFreezeState();
            if(freeze.IsFrozen || freeze.StateUpdatedAtUtc!=startFreeze) Interlocked.Increment(ref _dirtyGeneration);
            return PublicationMatches(pointer.CurrentPublicationId,pinned,freeze,startFreeze,generation,Volatile.Read(ref _dirtyGeneration));
        }
    }

    internal async Task SweepAsync(CancellationToken ct)
    {
        if(store is not FileOfflineShardBlobStore file) throw new InvalidOperationException("Global offline GC requires the file store.");
        await using var lease=await file.AcquireExclusiveGcLeaseAsync(ct);
        var live=new HashSet<string>(StringComparer.Ordinal);
        foreach(var reference in references) live.UnionWith(await reference.GetReferencedSha256sAsync(ct));
        var files=new List<OfflineBlobFile>();
        await foreach(var item in store.EnumerateAsync(ct)) files.Add(item);
        foreach(var item in files.Where(x=>IsCorruptOrphan(x,live)))
        { log.LogWarning("Deleting corrupt orphan offline shard {Sha}.",item.Sha256); store.TryDelete(item.Sha256); await repository.DeleteBlobRowAsync(item.Sha256,ct); }
        await repository.SweepAsync(live,files,options.Value.BlobGracePeriod,ct);
        foreach(var sha in await repository.ExpiredAsync(live,options.Value.BlobGracePeriod,ct))
        { store.TryDelete(sha); await repository.DeleteBlobRowAsync(sha,ct); }
        store.SweepStaleTempFiles(TimeSpan.FromHours(1));
    }
}
