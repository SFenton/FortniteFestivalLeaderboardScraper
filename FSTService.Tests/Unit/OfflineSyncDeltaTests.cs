using FSTService.Sync;
using FSTService.Sync.Offline;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class OfflineSyncDeltaTests
{
    [Fact]
    public void Deltas_reset_zero_and_stale_and_preserve_remove_then_readd()
    {
        var cache=new OfflineSyncManifestCache(Options.Create(new OfflineSyncOptions()));
        var shard=new OfflineShard("a",new string('a',64),1,1,1);
        var manifest=new OfflineManifest(1,4,99,1,[shard],[new(2,["a"],[]),new(3,[],["a"]),new(4,["a"],[])]);
        cache.Swap(new(new(1,1,1,null,null,null,null,null,null),new Dictionary<string,OfflineManifest>{{"offline-dir",manifest}},null,DateTimeOffset.UtcNow));
        var handler=new OfflineDirSyncDomainHandler(cache,Options.Create(new OfflineSyncOptions()));
        OfflineSyncManifestPayload Get(string? position)=> (OfflineSyncManifestPayload)handler.CreateResponse(position is null?SyncCursor.Empty:SyncCursor.Parse(SyncCursor.Create([new("offline-dir",position)]))).Payload;
        Assert.True(Get(null).Reset); Assert.True(Get("e1.0").Reset); Assert.False(Get("e1.1").Reset);
        Assert.True(Get("e1.5").Reset); Assert.False(Get("e1.4").Reset); Assert.Empty(Get("e1.4").Shards);
        var delta=Get("e1.2"); Assert.False(delta.Reset); Assert.Single(delta.Shards); Assert.Empty(delta.Removed);
    }

    [Fact]
    public void Building_and_unavailable_have_distinct_synthetic_positions()
    {
        var cache=new OfflineSyncManifestCache(Options.Create(new OfflineSyncOptions()));
        var handler=new OfflineDirSyncDomainHandler(cache,Options.Create(new OfflineSyncOptions()));
        var building=handler.CreateResponse(SyncCursor.Empty);
        cache.Swap(OfflineSyncSnapshot.Empty with {RefreshFailed=true});
        var unavailable=handler.CreateResponse(SyncCursor.Empty);
        Assert.Equal("building",building.Epoch); Assert.Equal("unavailable",unavailable.Epoch);
        Assert.False(building.CursorAvailable); Assert.False(unavailable.CursorAvailable);
        Assert.Equal(30,((OfflineSyncManifestPayload)building.Payload).RetryAfterSec);
        Assert.Equal(60,((OfflineSyncManifestPayload)unavailable.Payload).RetryAfterSec);
    }
}
