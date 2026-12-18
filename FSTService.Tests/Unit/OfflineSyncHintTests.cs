using System.Text.Json;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Offline;
using FSTService.Sync.Songs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class OfflineSyncHintTests
{
    [Fact]
    public void V2_has_independent_sequence_and_offline_subject_position()
    {
        using var temp=new TemporaryDirectory();
        var artworkOptions=Options.Create(new ArtworkSyncOptions());
        var songsOptions=Options.Create(new SongsSyncOptions());
        var artwork=temp.CreateStore(artworkOptions.Value);
        var songs=new SongsSyncStore(temp.Path,songsOptions.Value,NullLogger<SongsSyncStore>.Instance,TimeProvider.System);
        var meta=Substitute.For<IMetaDatabase>();
        meta.GetPublicationPointerState().Returns(new PublicationPointerState(42,null,null,null,null));
        var context=new PublicationReadContextService(meta,(NpgsqlDataSource)null!,Options.Create(new FeatureOptions()));
        var hub=new SyncHintHub(Options.Create(new SyncHintOptions()),NullLogger<SyncHintHub>.Instance);
        var offlineOptions=Options.Create(new OfflineSyncOptions{Enabled=true});
        var cache=new OfflineSyncManifestCache(offlineOptions);
        cache.Swap(new(new(1,1,1,null,null,null,null,null,null),new Dictionary<string,OfflineManifest>{{"offline-meta",new(1,2,42,1,[],[])} },"s1.7",DateTimeOffset.UtcNow));
        using var publisher=new SyncHintPublisherService(hub,songs,artwork,artworkOptions,songsOptions,Options.Create(new SyncHintOptions()),context,offline:cache,offlineOptions:offlineOptions);
        using var v1=JsonDocument.Parse(publisher.SerializeV1Frame("sync_hello",[],0));
        using var v2=JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello",[],0));
        Assert.Equal(1,v1.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal(1,v2.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal("e1.2",v2.RootElement.GetProperty("domains").GetProperty("offline-meta").GetString());
        Assert.Equal("s1.7",v2.RootElement.GetProperty("domains").GetProperty("offline-subjects").GetString());
        Assert.False(v1.RootElement.GetProperty("domains").TryGetProperty("offline-meta",out _));
    }
}
