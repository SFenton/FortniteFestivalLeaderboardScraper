using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FSTService.Api;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Songs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class SyncEndpointsTests
{
    [Fact]
    public async Task Sync_rejects_missing_or_invalid_app_version()
    {
        using var temp = new TemporaryDirectory();
        var registry = CreateRegistry(
            temp.CreateStore(),
            enabled: true,
            out var provider);
        await using var disposableProvider = provider;
        var context = CreateContext(provider);

        var result = SyncEndpoints.BuildSyncResult(
            context,
            "1.2.3.4.5",
            null,
            registry);
        await result.ExecuteAsync(context);

        Assert.Equal(
            StatusCodes.Status400BadRequest,
            context.Response.StatusCode);
        Assert.Equal(
            """{"status":"invalid_app_version"}""",
            await ReadBodyAsync(context));
    }

    [Fact]
    public async Task Sync_returns_exact_v1_headers_and_payload_shape()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        SyncVersionRouterTests.SeedItem(store, "song-a");
        var registry = CreateRegistry(
            store,
            enabled: true,
            out var provider);
        await using var disposableProvider = provider;
        var context = CreateContext(provider);

        var result = SyncEndpoints.BuildSyncResult(
            context,
            "2612.13.01",
            null,
            registry);
        await result.ExecuteAsync(context);
        var json = JsonDocument.Parse(
            await ReadBodyAsync(context));
        var root = json.RootElement;
        var artwork = root
            .GetProperty("domains")
            .GetProperty("artwork");
        var item = Assert.Single(
            artwork.GetProperty("items").EnumerateArray());

        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        Assert.Equal(1, root.GetProperty("syncVersion").GetInt32());
        Assert.Equal(
            "2612.13.01",
            root.GetProperty("appVersion").GetString());
        Assert.StartsWith(
            "s1.",
            root.GetProperty("cursor").GetString());
        Assert.Equal(1, artwork.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("ready", artwork.GetProperty("status").GetString());
        Assert.True(artwork.GetProperty("reset").GetBoolean());
        Assert.Equal(1, artwork.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, artwork.GetProperty("readyCount").GetInt32());
        Assert.Equal("song-a", item.GetProperty("songId").GetString());
        Assert.Equal(64, item.GetProperty("sha256").GetString()!.Length);
        Assert.Equal(
            $"/api/sync/artwork/{item.GetProperty("sha256").GetString()}",
            item.GetProperty("url").GetString());
        Assert.Empty(artwork.GetProperty("removed").EnumerateArray());
        Assert.Equal(
            "public, max-age=0, must-revalidate",
            context.Response.Headers.CacheControl.ToString());
        Assert.Equal(
            "Accept-Encoding",
            context.Response.Headers.Vary.ToString());
        Assert.Matches(
            "^\"s1-[0-9a-f]{64}\"$",
            context.Response.Headers.ETag.ToString());
        Assert.Equal(
            $"{store.GetSnapshot().Epoch}.{store.GetSnapshot().Revision}",
            artwork.GetProperty("position").GetString());
    }

    [Fact]
    public async Task Sync_returns_304_for_matching_strong_etag()
    {
        using var temp = new TemporaryDirectory();
        var registry = CreateRegistry(
            temp.CreateStore(),
            enabled: true,
            out var provider);
        await using var disposableProvider = provider;
        var first = CreateContext(provider);
        var firstResult = SyncEndpoints.BuildSyncResult(
            first,
            "1.0",
            null,
            registry);
        await firstResult.ExecuteAsync(first);
        var etag = first.Response.Headers.ETag.ToString();
        var conditional = CreateContext(provider);
        conditional.Request.Headers.IfNoneMatch = etag;

        var result = SyncEndpoints.BuildSyncResult(
            conditional,
            "1.0",
            null,
            registry);
        await result.ExecuteAsync(conditional);

        Assert.Equal(
            StatusCodes.Status304NotModified,
            conditional.Response.StatusCode);
        Assert.Equal(etag, conditional.Response.Headers.ETag.ToString());
        Assert.Empty(await ReadBodyAsync(conditional));
    }

    [Fact]
    public async Task Sync_omitted_domains_preserves_artwork_only_etag()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        SyncVersionRouterTests.SeedItem(store, "song-a");
        var v5Registry = CreateRegistry(
            store,
            enabled: true,
            out var v5Provider);
        await using var v5Disposable = v5Provider;
        var first = CreateContext(v5Provider);
        await SyncEndpoints.BuildSyncResult(
                first,
                "1.0",
                null,
                v5Registry)
            .ExecuteAsync(first);

        var songsStore = CreateSongsStore(temp);
        SeedSongs(songsStore);
        var registry = CreateMultiDomainRegistry(
            store,
            songsStore,
            out var provider);
        await using var disposable = provider;
        var context = CreateContext(provider);
        await SyncEndpoints.BuildSyncResult(
                context,
                "1.0",
                null,
                registry)
            .ExecuteAsync(context);
        using var json = JsonDocument.Parse(
            await ReadBodyAsync(context));

        Assert.Equal(
            first.Response.Headers.ETag,
            context.Response.Headers.ETag);
        Assert.Equal(
            ["artwork"],
            json.RootElement
                .GetProperty("domains")
                .EnumerateObject()
                .Select(property => property.Name));
    }

    [Fact]
    public async Task Sync_present_domains_selects_canonical_registered_set()
    {
        using var temp = new TemporaryDirectory();
        var artworkStore = temp.CreateStore();
        SyncVersionRouterTests.SeedItem(artworkStore, "art-a");
        var songsStore = CreateSongsStore(temp);
        SeedSongs(songsStore);
        var registry = CreateMultiDomainRegistry(
            artworkStore,
            songsStore,
            out var provider);
        await using var disposable = provider;
        var context = CreateContext(provider);

        await SyncEndpoints.BuildSyncResult(
                context,
                "1.0",
                null,
                registry,
                "songs,unknown,artwork,songs")
            .ExecuteAsync(context);
        using var json = JsonDocument.Parse(
            await ReadBodyAsync(context));
        var domainNames = json.RootElement
            .GetProperty("domains")
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();

        Assert.Equal(["artwork", "songs"], domainNames);
        Assert.Equal(
            "public, max-age=0, must-revalidate",
            context.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Sync_present_domains_preserves_unselected_cursor_position()
    {
        using var temp = new TemporaryDirectory();
        var artworkStore = temp.CreateStore();
        var songsStore = CreateSongsStore(temp);
        SeedSongs(songsStore);
        var registry = CreateMultiDomainRegistry(
            artworkStore,
            songsStore,
            out var provider);
        await using var disposable = provider;
        var context = CreateContext(provider);
        var requestCursor = SyncCursor.Create(
            [
                new KeyValuePair<string, string>(
                    "artwork",
                    "untouched.17"),
            ]);

        await SyncEndpoints.BuildSyncResult(
                context,
                "1.0",
                requestCursor,
                registry,
                "songs")
            .ExecuteAsync(context);
        using var json = JsonDocument.Parse(
            await ReadBodyAsync(context));
        var responseCursor = SyncCursor.Parse(
            json.RootElement
                .GetProperty("cursor")
                .GetString());

        Assert.True(responseCursor.TryGetPosition(
            "artwork",
            out var artworkPosition));
        Assert.Equal("untouched.17", artworkPosition);
    }

    [Theory]
    [InlineData("")]
    [InlineData("artwork,")]
    [InlineData(",artwork")]
    [InlineData("ARTWORK")]
    [InlineData("bad_domain")]
    [InlineData("a,b,c,d,e,f,g,h,i,j,k,l,m,n,o,p,q")]
    public async Task Sync_rejects_invalid_domain_filter(
        string domains)
    {
        using var temp = new TemporaryDirectory();
        var registry = CreateRegistry(
            temp.CreateStore(),
            enabled: true,
            out var provider);
        await using var disposable = provider;
        var context = CreateContext(provider);

        await SyncEndpoints.BuildSyncResult(
                context,
                "1.0",
                null,
                registry,
                domains)
            .ExecuteAsync(context);

        Assert.Equal(
            StatusCodes.Status400BadRequest,
            context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        Assert.Equal(
            """{"status":"invalid_sync_domains"}""",
            await ReadBodyAsync(context));
    }

    [Fact]
    public async Task Sync_accepts_16_domains_and_384_characters_but_rejects_385()
    {
        using var temp=new TemporaryDirectory();
        var registry=CreateRegistry(temp.CreateStore(),true,out var provider);
        await using var disposable=provider;
        var accepted=CreateContext(provider);
        await SyncEndpoints.BuildSyncResult(accepted,"1.0",null,registry,string.Join(',',Enumerable.Range(0,16).Select(x=>((char)('a'+x)).ToString()))).ExecuteAsync(accepted);
        Assert.Equal(200,accepted.Response.StatusCode);
        var length384=string.Join(',',Enumerable.Range(0,12).Select(i=>new string((char)('a'+i),i==11?32:31)));
        Assert.Equal(384,length384.Length);
        var lengthAccepted=CreateContext(provider);
        await SyncEndpoints.BuildSyncResult(lengthAccepted,"1.0",null,registry,length384).ExecuteAsync(lengthAccepted);
        Assert.Equal(200,lengthAccepted.Response.StatusCode);
        var rejected=CreateContext(provider);
        await SyncEndpoints.BuildSyncResult(rejected,"1.0",null,registry,length384+"a").ExecuteAsync(rejected);
        Assert.Equal(400,rejected.Response.StatusCode);
    }

    [Fact]
    public async Task Artwork_rejects_non_canonical_hashes_and_missing_objects()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        var malformed = CreateContext();
        var invalid = SyncEndpoints.BuildArtworkResult(
            malformed,
            new string('A', 64),
            store);
        await invalid.ExecuteAsync(malformed);
        var missing = CreateContext();
        var notFound = SyncEndpoints.BuildArtworkResult(
            missing,
            new string('a', 64),
            store);
        await notFound.ExecuteAsync(missing);

        Assert.Equal(
            StatusCodes.Status400BadRequest,
            malformed.Response.StatusCode);
        Assert.Equal(
            StatusCodes.Status404NotFound,
            missing.Response.StatusCode);
        Assert.Equal(
            "no-store",
            missing.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Artwork_returns_immutable_file_headers_and_conditional_304()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        var sha256 = new string('a', 64);
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        using (var lease =
               TemporaryDirectory.AcquireLease(store))
        {
            await store.WriteObjectAsync(
                lease,
                sha256,
                bytes,
                CancellationToken.None);
        }

        SyncVersionRouterTests.SeedItem(store, "song-a");
        var first = CreateContext();

        var result = SyncEndpoints.BuildArtworkResult(
            first,
            sha256,
            store);
        await result.ExecuteAsync(first);
        Assert.Equal(bytes, Convert.FromBase64String(
            Convert.ToBase64String(
                await ReadBodyBytesAsync(first))));
        Assert.Equal(
            "public, max-age=31536000, immutable",
            first.Response.Headers.CacheControl.ToString());
        Assert.Equal(
            $"\"{sha256}\"",
            first.Response.Headers.ETag.ToString());
        Assert.Equal(
            "nosniff",
            first.Response.Headers["X-Content-Type-Options"]
                .ToString());

        var conditional = CreateContext();
        conditional.Request.Headers.IfNoneMatch =
            first.Response.Headers.ETag.ToString();
        var notModified = SyncEndpoints.BuildArtworkResult(
            conditional,
            sha256,
            store);
        await notModified.ExecuteAsync(conditional);
        Assert.Equal(
            StatusCodes.Status304NotModified,
            conditional.Response.StatusCode);
    }

    private static SyncDomainRegistry CreateRegistry(
        ArtworkSyncStore store,
        bool enabled,
        out ServiceProvider provider)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<JsonOptions>(_ => { });
        services.AddSingleton(store);
        services.Configure<ArtworkSyncOptions>(options =>
            options.Enabled = enabled);
        services.AddSingleton<ArtworkSyncDomainHandler>();
        provider = services.BuildServiceProvider();
        return new SyncDomainRegistry(
            [
                new SyncDomainRegistration(
                    ArtworkSyncDomainHandler.DomainId,
                    ArtworkSyncDomainHandler.SchemaVersion,
                    SyncVersionRouterTests.Parse("0.1.0"),
                    null,
                    typeof(ArtworkSyncDomainHandler)),
            ],
            provider);
    }

    private static SyncDomainRegistry CreateMultiDomainRegistry(
        ArtworkSyncStore artwork,
        SongsSyncStore songs,
        out ServiceProvider provider)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<JsonOptions>(_ => { });
        services.AddSingleton(artwork);
        services.AddSingleton(songs);
        services.Configure<ArtworkSyncOptions>(
            options => options.Enabled = true);
        services.Configure<SongsSyncOptions>(
            options => options.Enabled = true);
        services.AddSingleton<ArtworkSyncDomainHandler>();
        services.AddSingleton<SongsSyncDomainHandler>();
        provider = services.BuildServiceProvider();
        return new SyncDomainRegistry(
            [
                new SyncDomainRegistration(
                    ArtworkSyncDomainHandler.DomainId,
                    ArtworkSyncDomainHandler.SchemaVersion,
                    SyncVersionRouterTests.Parse("0.1.0"),
                    null,
                    typeof(ArtworkSyncDomainHandler),
                    DefaultIncluded: true),
                new SyncDomainRegistration(
                    SongsSyncDomainHandler.DomainId,
                    SongsSyncDomainHandler.SchemaVersion,
                    SyncVersionRouterTests.Parse("0.1.0"),
                    null,
                    typeof(SongsSyncDomainHandler),
                    DefaultIncluded: false),
            ],
            provider);
    }

    private static SongsSyncStore CreateSongsStore(
        TemporaryDirectory temp) =>
        new(
            temp.Path,
            new SongsSyncOptions(),
            NullLogger<SongsSyncStore>.Instance,
            new FakeTimeProvider(DateTimeOffset.UtcNow));

    private static void SeedSongs(SongsSyncStore store)
    {
        var json =
            """{"songId":"song-a","title":"Song A"}"""u8
                .ToArray();
        Assert.True(store.TryAcquireWriterLock(out var lease));
        using (lease)
        {
            var state = store.LoadStateForWriter(lease);
            Assert.True(store.ApplySnapshot(
                lease,
                state,
                new SongsWireSnapshot(
                    1,
                    1,
                    "1",
                    [
                        new SongWireItem(
                            "song-a",
                            json,
                            Convert.ToHexStringLower(
                                SHA256.HashData(json))),
                    ])));
        }
    }

    private static DefaultHttpContext CreateContext(
        IServiceProvider? provider = null)
    {
        if (provider is null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOptions();
            provider = services.BuildServiceProvider();
        }

        var context = new DefaultHttpContext
        {
            RequestServices = provider,
        };
        context.Request.Method = HttpMethods.Get;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadBodyAsync(
        HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(
            context.Response.Body,
            leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static async Task<byte[]> ReadBodyBytesAsync(
        HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var memory = new MemoryStream();
        await context.Response.Body.CopyToAsync(memory);
        return memory.ToArray();
    }
}
