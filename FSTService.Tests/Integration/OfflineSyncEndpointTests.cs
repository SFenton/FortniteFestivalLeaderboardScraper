using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Offline;
using FSTService.Sync.Songs;
using FSTService.Tests.Unit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace FSTService.Tests.Integration;

public sealed class OfflineSyncEndpointTests
{
    [Fact]
    public async Task Http_ready_building_unavailable_caps_and_snapshot_coherence()
    {
        using var temp=new TemporaryDirectory();
        var cache=new OfflineSyncManifestCache(Options.Create(new OfflineSyncOptions{Enabled=true}));
        var builder=WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRateLimiter(options=>options.AddPolicy("public",context=>RateLimitPartition.GetNoLimiter("test")));
        builder.Services.AddSingleton(cache);
        builder.Services.AddSingleton(Options.Create(new OfflineSyncOptions{Enabled=true}));
        var store=new FileOfflineShardBlobStore(temp.Path,"Host=localhost",NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        builder.Services.AddSingleton<IOfflineShardBlobStore>(store);
        var artwork=temp.CreateStore();
        var songs=new SongsSyncStore(temp.Path,new SongsSyncOptions(),NullLogger<SongsSyncStore>.Instance,TimeProvider.System);
        builder.Services.AddSingleton(artwork);
        var meta=Substitute.For<IMetaDatabase>();
        var context=new PublicationReadContextService(meta,(NpgsqlDataSource)null!,Options.Create(new FeatureOptions()));
        var hub=new SyncHintHub(Options.Create(new SyncHintOptions()),NullLogger<SyncHintHub>.Instance);
        var publisher=new SyncHintPublisherService(hub,songs,artwork,Options.Create(new ArtworkSyncOptions()),Options.Create(new SongsSyncOptions()),Options.Create(new SyncHintOptions()),context);
        builder.Services.AddSingleton(hub); builder.Services.AddSingleton(publisher);
        var types=new[]{typeof(OfflineMetaSyncDomainHandler),typeof(OfflineDirSyncDomainHandler),typeof(OfflineBoardsSyncDomainHandler),typeof(OfflineBandboardsSyncDomainHandler),typeof(OfflineRankingsSyncDomainHandler),typeof(OfflineProfilesSyncDomainHandler)};
        foreach(var type in types) builder.Services.AddSingleton(type);
        Assert.True(AppVersion.TryParse("0.1.0",out var minimum));
        builder.Services.AddSingleton(provider=>new SyncDomainRegistry(types.Select(type=>new SyncDomainRegistration((string)type.GetField("DomainId")!.GetRawConstantValue()!, (int)type.GetField("SchemaVersion")!.GetRawConstantValue()!,minimum,null,type,false)),provider));
        await using var app=builder.Build();
        app.UseRateLimiter(); app.MapSyncEndpoints();
        await app.StartAsync();
        using var client=app.GetTestClient();
        const string domains="offline-meta,offline-dir,offline-boards,offline-bandboards,offline-rankings,offline-profiles";
        var path=$"/api/sync?appVersion=1.0&domains={domains}";
        var cold=await client.GetAsync(path); Assert.Equal(HttpStatusCode.OK,cold.StatusCode);
        var coldBody=await cold.Content.ReadFromJsonAsync<JsonElement>();
        Assert.All(coldBody.GetProperty("domains").EnumerateObject(),x=>{Assert.Equal("building",x.Value.GetProperty("status").GetString());Assert.Equal(x.Name=="offline-rankings"?2:1,x.Value.GetProperty("schemaVersion").GetInt32());});
        var ready=new OfflineSyncSnapshot(new(1,1,1,null,null,null,null,null,null),types.Select((type,i)=>(Key:(string)type.GetField("DomainId")!.GetRawConstantValue()!,Manifest:new OfflineManifest(1,i+1,42,1,[new("a",new string('a',64),1,1,1)],[]))).ToDictionary(x=>x.Key,x=>x.Manifest),null,DateTimeOffset.UtcNow);
        cache.Swap(ready);
        var response=await client.GetAsync(path);
        var body=await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.All(body.GetProperty("domains").EnumerateObject(),x=>{Assert.Equal("ready",x.Value.GetProperty("status").GetString());Assert.Equal(42,x.Value.GetProperty("publicationId").GetInt64());Assert.Equal(x.Name=="offline-rankings"?2:1,x.Value.GetProperty("schemaVersion").GetInt32());});
        Assert.NotEqual(cold.Headers.ETag,response.Headers.ETag);
        cache.Swap(ready with {RefreshFailed=true});
        var unavailable=await client.GetAsync(path);
        var unavailableBody=await unavailable.Content.ReadFromJsonAsync<JsonElement>();
        Assert.All(unavailableBody.GetProperty("domains").EnumerateObject(),x=>Assert.Equal("unavailable",x.Value.GetProperty("status").GetString()));
        Assert.NotEqual(response.Headers.ETag,unavailable.Headers.ETag);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/api/sync?appVersion=1.0&domains="+string.Join(',',Enumerable.Range(0,17).Select(i=>$"d{i}")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/sync?appVersion=1.0&domains="+string.Join(',',Enumerable.Range(0,16).Select(i=>$"d{i}")))).StatusCode);
        var boundary=string.Join(',',Enumerable.Range(0,16).Select(i=>((char)('a'+i)).ToString()+new string('x',i==15?23:22)));
        Assert.Equal(384,boundary.Length);
        Assert.Equal(HttpStatusCode.OK,(await client.GetAsync("/api/sync?appVersion=1.0&domains="+boundary)).StatusCode);
        var over=boundary.Insert(boundary.IndexOf(','), "x");
        Assert.Equal(385,over.Length);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/api/sync?appVersion=1.0&domains="+over)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await client.GetAsync("/api/sync/ws?v=3")).StatusCode);
        var blob=await store.WriteRawFstcAsync("{}"u8.ToArray(),CancellationToken.None);
        using var request=new HttpRequestMessage(HttpMethod.Get,$"/api/sync/offline/v1/{blob.Sha256}");
        request.Headers.TryAddWithoutValidation("Range","bytes=0-1"); request.Headers.AcceptEncoding.ParseAdd("gzip");
        var blobResponse=await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK,blobResponse.StatusCode);
        Assert.Equal("application/vnd.fst.offline+gzip",blobResponse.Content.Headers.ContentType!.MediaType);
        Assert.False(blobResponse.Content.Headers.ContentEncoding.Any());
        Assert.Equal(blob.WireBytes,blobResponse.Content.Headers.ContentLength);
        Assert.Equal("none",Assert.Single(blobResponse.Headers.GetValues("Accept-Ranges")));
        var conditional=new HttpRequestMessage(HttpMethod.Get,$"/api/sync/offline/v1/{blob.Sha256}");
        conditional.Headers.IfNoneMatch.Add(blobResponse.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified,(await client.SendAsync(conditional)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/api/sync/offline/v1/"+new string('a',64))).StatusCode);
    }
}
