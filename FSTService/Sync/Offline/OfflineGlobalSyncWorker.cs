using System.Threading.Channels;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Offline;

/// <summary>Full-worker publication builder for the enabled global offline domains.</summary>
public sealed class OfflineGlobalSyncWorker(IMetaDatabase meta, OfflineSyncRepository repository, OfflineGlobalSyncBuilder builder,
    IOfflineShardBlobStore store, IEnumerable<IOfflineBlobReferenceSource> references, BackgroundWorkCoordinator background,
    IOptions<OfflineSyncOptions> options, ILogger<OfflineGlobalSyncWorker> log, TimeProvider? time = null)
    : BackgroundService, IOfflineGlobalSyncTrigger
{
    private readonly Channel<string> _signals=Channel.CreateBounded<string>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });
    private int _dirtyGeneration;
    public void Request(string reason) => _signals.Writer.TryWrite(reason);
    internal bool TryTakeSignal() => _signals.Reader.TryRead(out _);

    internal static bool PublicationMatches(long? current,long pinned,PublicReadFreezeState freeze,DateTimeOffset? start,int generation,int dirtyGeneration) =>
        current==pinned && !freeze.IsFrozen && freeze.StateUpdatedAtUtc==start && generation==dirtyGeneration;

    internal static bool IsCorruptOrphan(OfflineBlobFile file,IReadOnlySet<string> live) =>
        OfflineBlobGcWorker.IsCorruptOrphan(file,live);

    internal static DateTimeOffset? ComputeNextProfilesDue(DateTimeOffset? profilesBuiltAt, DateTimeOffset now, TimeSpan interval, bool rebuiltProfiles) =>
        rebuiltProfiles ? now + interval : (profilesBuiltAt.HasValue ? profilesBuiltAt.Value + interval : now);

    internal static bool IsProfilesRefreshDue(DateTimeOffset? nextProfilesDue, DateTimeOffset now) =>
        nextProfilesDue.HasValue && now >= nextProfilesDue.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock=time??TimeProvider.System; var nextReconcile=DateTimeOffset.MinValue;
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
                if(!freeze.IsFrozen && pointer.CurrentPublicationId.HasValue && TryTakeSignal())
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
        ct.ThrowIfCancellationRequested();
        if (!background.TryBeginBackgroundOperation(out var operation)) return;
        using (operation)
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, background.BackgroundToken))
            await OfflineBlobGcWorker.SweepAsync(repository,store,references,options.Value.BlobGracePeriod,log,linked.Token);
    }
}
