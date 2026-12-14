using System.Text.Json;
using FSTService.Api;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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
            "public, max-age=60, stale-while-revalidate=300",
            context.Response.Headers.CacheControl.ToString());
        Assert.Equal(
            "Accept-Encoding",
            context.Response.Headers.Vary.ToString());
        Assert.Matches(
            "^\"s1-[0-9a-f]{64}\"$",
            context.Response.Headers.ETag.ToString());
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
