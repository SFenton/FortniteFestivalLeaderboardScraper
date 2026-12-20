using System.Security.Cryptography;
using System.Text.Json;
using FSTService.Api;
using FSTService.Sync;
using FSTService.Sync.Subjects;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class SyncSubjectsEndpointTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private const string Band = "12345678-1234-4123-8123-123456789abc";
    [Theory]
    [InlineData("p:0123456789abcdef0123456789abcdef", true)]
    [InlineData("b:12345678-1234-4123-8123-123456789abc", true)]
    [InlineData("p:0123456789ABCDEF0123456789abcdef", false)]
    [InlineData("b:12345678-1234-0123-8123-123456789abc", false)]
    [InlineData("b:12345678-1234-4123-7123-123456789abc", false)]
    [InlineData("p:abc", false)]
    [InlineData("p:0123456789abcdef0123456789abcdef\n", false)]
    [InlineData("b:12345678-1234-4123-8123-123456789abc\n", false)]
    [InlineData(" p:0123456789abcdef0123456789abcdef", false)]
    public void Validates_canonical_ids(string value, bool expected) => Assert.Equal(expected, OfflineSubjectKey.TryParse(value, out _));

    [Theory]
    [InlineData(null)]
    [InlineData("bad-version")]
    public async Task Invalid_app_version_has_no_store(string? version)
    {
        var context = Context();
        await (await SyncEndpoints.BuildSubjectsResult(context, version, $"p:{Id}", null, (_, _) => throw new Exception("must not read"), NullLoggerFactory.Instance)).ExecuteAsync(context);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        using var doc = JsonDocument.Parse(Body(context));
        Assert.Equal("invalid_app_version", doc.RootElement.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(null, "invalid_subjects")]
    [InlineData("", "invalid_subjects")]
    [InlineData("p:0123456789abcdef0123456789abcdef,", "invalid_subjects")]
    [InlineData("p:0123456789abcdef0123456789abcdef,p:0123456789abcdef0123456789abcdef", "invalid_subjects")]
    [InlineData(" p:0123456789abcdef0123456789abcdef", "invalid_subjects")]
    [InlineData("p:00000000000000000000000000000001,p:00000000000000000000000000000002,p:00000000000000000000000000000003,p:00000000000000000000000000000004,p:00000000000000000000000000000005,p:00000000000000000000000000000006,p:00000000000000000000000000000007,p:00000000000000000000000000000008,p:00000000000000000000000000000009", "too_many_subjects")]
    public async Task Invalid_subjects_have_no_store(string? subjects, string expected)
    {
        var context = Context();
        await (await SyncEndpoints.BuildSubjectsResult(context, "1.0", subjects, null, (_, _) => throw new Exception("must not read"), NullLoggerFactory.Instance)).ExecuteAsync(context);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        using var doc = JsonDocument.Parse(Body(context));
        Assert.Equal(expected, doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Uniform_statuses_cursor_and_conditional_etag()
    {
        var context = Context();
        var key = new OfflineSubjectKey(0, Id);
        var band = new OfflineSubjectKey(1, Band);
        var manifest = new OfflineSubjectManifest(1, 4, [new("p.scores", new string('a', 64), 1, 2, 3, 7), new("p.bands", new string('b', 64), 1, 2, 1, 4)], [new("p.rivals_lb", 6)]);
        var rows = new Dictionary<string, OfflineSubjectReadResult>
        {
            [key.WireKey] = new(key, true, 1, 7, 42, "ready", manifest),
            [band.WireKey] = new(band, false, null, null, null, null, null),
        };
        var cursor = SyncCursor.Create([new(key.WireKey, "s1.5")]);
        var result = await SyncEndpoints.BuildSubjectsResult(context, "1.0", $"{key.WireKey},{band.WireKey}", cursor, (_, _) => Task.FromResult<IReadOnlyDictionary<string, OfflineSubjectReadResult>>(rows), NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);
        Assert.Equal("private, no-cache", context.Response.Headers.CacheControl);
        Assert.Equal("Accept-Encoding", context.Response.Headers.Vary);
        Assert.Equal("\"s1-" + Convert.ToHexStringLower(SHA256.HashData(Body(context))) + "\"", context.Response.Headers.ETag);
        using var doc = JsonDocument.Parse(Body(context));
        var player = doc.RootElement.GetProperty("subjects").GetProperty(key.WireKey);
        Assert.Equal("ready", player.GetProperty("status").GetString());
        Assert.Equal("s1.7", player.GetProperty("position").GetString());
        Assert.Equal(42, player.GetProperty("publicationId").GetInt64());
        Assert.Equal(JsonValueKind.Null, player.GetProperty("dirEpoch").ValueKind);
        Assert.Equal(JsonValueKind.Null, player.GetProperty("retryAfterSec").ValueKind);
        Assert.Equal("p.scores", Assert.Single(player.GetProperty("shards").EnumerateArray()).GetProperty("key").GetString());
        Assert.Equal("p.rivals_lb", Assert.Single(player.GetProperty("removed").EnumerateArray()).GetString());
        Assert.False(player.GetProperty("shards")[0].TryGetProperty("rev", out _));
        var absent = doc.RootElement.GetProperty("subjects").GetProperty(band.WireKey);
        Assert.True(absent.GetProperty("purge").GetBoolean());
        Assert.Equal("not_registered", absent.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, absent.GetProperty("position").ValueKind);
        var output = SyncCursor.Parse(doc.RootElement.GetProperty("cursor").GetString());
        Assert.True(output.TryGetPosition(key.WireKey, out _)); Assert.False(output.TryGetPosition(band.WireKey, out _));
        var conditional = Context(); conditional.Request.Headers.IfNoneMatch = context.Response.Headers.ETag;
        await (await SyncEndpoints.BuildSubjectsResult(conditional, "1.0", $"{key.WireKey},{band.WireKey}", cursor, (_, _) => Task.FromResult<IReadOnlyDictionary<string, OfflineSubjectReadResult>>(rows), NullLoggerFactory.Instance)).ExecuteAsync(conditional);
        Assert.Equal(304, conditional.Response.StatusCode);
    }

    [Fact]
    public async Task Building_unavailable_and_reset_are_distinct()
    {
        var key = new OfflineSubjectKey(0, Id);
        var shard = new OfflineSubjectShard("p.scores", new string('a', 64), 1, 2, 3, 6);
        var row = new OfflineSubjectReadResult(key, true, 1, 7, 42, "ready", new(1, 5, [shard], []));
        Assert.True(OfflineSubjectManifestPolicy.Build(row, SyncCursor.Empty).Reset);
        Assert.True(OfflineSubjectManifestPolicy.Build(row, SyncCursor.Parse(SyncCursor.Create([new(key.WireKey, "s2.6")]))).Reset);
        Assert.True(OfflineSubjectManifestPolicy.Build(row, SyncCursor.Parse(SyncCursor.Create([new(key.WireKey, "s1.4")]))).Reset);
        Assert.True(OfflineSubjectManifestPolicy.Build(row, SyncCursor.Parse(SyncCursor.Create([new(key.WireKey, "s1.8")]))).Reset);
        Assert.Empty(OfflineSubjectManifestPolicy.Build(row, SyncCursor.Parse(SyncCursor.Create([new(key.WireKey, "s1.7")]))).Shards);
        Assert.Equal(30, OfflineSubjectManifestPolicy.Build(row with { Status = null }, SyncCursor.Empty).RetryAfterSec);
        var context = Context();
        await (await SyncEndpoints.BuildSubjectsResult(context, "1.0", key.WireKey, null, (_, _) => throw new TimeoutException(), NullLoggerFactory.Instance)).ExecuteAsync(context);
        Assert.Equal("no-store", context.Response.Headers.CacheControl); Assert.False(context.Response.Headers.ContainsKey("ETag"));
        using var doc = JsonDocument.Parse(Body(context));
        Assert.Equal("unavailable", doc.RootElement.GetProperty("subjects").GetProperty(key.WireKey).GetProperty("status").GetString());
        Assert.Equal(60, doc.RootElement.GetProperty("subjects").GetProperty(key.WireKey).GetProperty("retryAfterSec").GetInt32());
    }

    [Fact]
    public void Merge_preserves_shard_revisions_and_tracks_removals()
    {
        var first = OfflineSubjectManifestPolicy.Merge(null, [new("p.scores", "a", 1, 2, 3, 0)], 5);
        var same = OfflineSubjectManifestPolicy.Merge(first, [new("p.scores", "a", 1, 2, 3, 0)], 6);
        Assert.Equal(5, same.Shards[0].Rev); Assert.True(OfflineSubjectManifestPolicy.Same(same, same.Shards, 42, 42, 1));
        Assert.False(OfflineSubjectManifestPolicy.Same(same, same.Shards, 41, 42, 1));
        var removed = OfflineSubjectManifestPolicy.Merge(same, [], 7);
        Assert.Equal(7, Assert.Single(removed.Removed).Rev);
        var reappeared = OfflineSubjectManifestPolicy.Merge(removed, [new("p.scores", "b", 1, 2, 3, 0)], 8);
        Assert.Empty(reappeared.Removed); Assert.Equal(8, reappeared.Shards[0].Rev);
    }

    private static DefaultHttpContext Context()
    {
        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceCollection().AddLogging().AddOptions().Configure<JsonOptions>(_ => { }).BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        return context;
    }
    private static byte[] Body(HttpContext context) => ((MemoryStream)context.Response.Body).ToArray();
}
