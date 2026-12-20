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
    public async Task V2_has_independent_sequence_and_offline_subject_position()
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
        var clock = new HintClock();
        using var publisher=new SyncHintPublisherService(hub,songs,artwork,artworkOptions,songsOptions,Options.Create(new SyncHintOptions()),context,clock,offline:cache,offlineOptions:offlineOptions);
        using var v1=JsonDocument.Parse(publisher.SerializeV1Frame("sync_hello",[],0));
        using var v2=JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello",[],0));
        Assert.Equal(1,v1.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal(1,v2.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal("e1.2",v2.RootElement.GetProperty("domains").GetProperty("offline-meta").GetString());
        Assert.Equal("s1.7",v2.RootElement.GetProperty("domains").GetProperty("offline-subjects").GetString());
        Assert.False(v1.RootElement.GetProperty("domains").TryGetProperty("offline-meta",out _));

        publisher.PublishChanged(["offline-subjects"]);
        using (var afterFirst = JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello", [], 0)))
            Assert.Equal(3, afterFirst.RootElement.GetProperty("seq").GetInt64());
        publisher.PublishChanged(["offline-subjects"]);
        using (var throttled = JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello", [], 0)))
            Assert.Equal(4, throttled.RootElement.GetProperty("seq").GetInt64());
        clock.Advance(TimeSpan.FromSeconds(15));
        publisher.PublishChanged(["offline-subjects"]);
        using (var afterInterval = JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello", [], 0)))
            Assert.Equal(6, afterInterval.RootElement.GetProperty("seq").GetInt64());
        publisher.PublishChanged(["offline-subjects"]);
        publisher.PublishChanged(["songs"]);
        using (var piggybacked = JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello", [], 0)))
            Assert.Equal(8, piggybacked.RootElement.GetProperty("seq").GetInt64());

        var manifests = Enumerable.Range(0, 100).ToDictionary(
            i => $"offline-{i:D3}-{new string('x', 40)}",
            _ => new OfflineManifest(1, 2, 42, 1, [], []));
        manifests["offline-meta"] = new OfflineManifest(1, 2, 42, 1, [], []);
        manifests["wrong-epoch"] = new OfflineManifest(2, 2, 42, 1, [], []);
        cache.Swap(new(new(1,1,1,null,null,null,null,null,null), manifests, "s1.7", DateTimeOffset.UtcNow));
        using (var trimmed = JsonDocument.Parse(publisher.SerializeV2Frame("sync_changed", ["offline-meta"], 0)))
        {
            var domains = trimmed.RootElement.GetProperty("domains");
            Assert.Equal("e1.2", domains.GetProperty("offline-meta").GetString());
            Assert.Equal("s1.7", domains.GetProperty("offline-subjects").GetString());
            Assert.True(domains.TryGetProperty("artwork", out _));
            Assert.Equal(3, domains.EnumerateObject().Count());
            Assert.Equal("offline-meta", Assert.Single(trimmed.RootElement.GetProperty("changed").EnumerateArray()).GetString());
        }
        Assert.Empty(publisher.SerializeV2Frame("sync_changed", [new string('x', 5000)], 0));

        cache.Swap(new(new(1,1,1,null,null,null,null,null,null), manifests, "s1.7", DateTimeOffset.UtcNow, RefreshFailed: true));
        using (var failed = JsonDocument.Parse(publisher.SerializeV2Frame("sync_hello", [], 0)))
        {
            Assert.False(failed.RootElement.GetProperty("domains").TryGetProperty("offline-meta", out _));
            Assert.Equal("s1.7", failed.RootElement.GetProperty("domains").GetProperty("offline-subjects").GetString());
        }

        var reader = Substitute.For<IOfflineSubjectWatermarkReader>();
        reader.GetSubjectPositionAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<string?>(new InvalidOperationException("watermark unavailable")));
        using var fallbackPublisher = new SyncHintPublisherService(hub, songs, artwork, artworkOptions, songsOptions,
            Options.Create(new SyncHintOptions()), context, offline: cache, offlineOptions: offlineOptions,
            subjectWatermarks: reader);
        await fallbackPublisher.StartAsync(CancellationToken.None);
        try
        {
            using var fallback = JsonDocument.Parse(fallbackPublisher.CreateHelloFrame(2));
            Assert.Equal("s1.7", fallback.RootElement.GetProperty("domains").GetProperty("offline-subjects").GetString());
            _ = reader.Received(1).GetSubjectPositionAsync(Arg.Any<CancellationToken>());
        }
        finally { await fallbackPublisher.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    private sealed class HintClock : TimeProvider
    {
        private long _ticks;
        public override long GetTimestamp() => _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan interval) => _ticks += interval.Ticks;
    }
}
