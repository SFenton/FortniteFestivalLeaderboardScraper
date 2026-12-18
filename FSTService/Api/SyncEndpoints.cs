using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using FSTService.Sync.Hints;
using FSTService.Sync.Offline;
using FSTService.Sync.Subjects;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;

namespace FSTService.Api;

/// <summary>Maps version-routed sync manifests and immutable artwork objects.</summary>
/// <remarks>
/// Production requires a Cloudflare Cache Rule for
/// <c>/api/sync/artwork/*</c> that makes extensionless objects eligible for
/// cache while respecting the origin Cache-Control headers.
/// </remarks>
public static class SyncEndpoints
{
    private const string SyncCacheControl =
        "public, max-age=0, must-revalidate";
    private const string ObjectCacheControl =
        "public, max-age=31536000, immutable";
    private static readonly Regex ObjectHashPattern = new(
        "^[0-9a-f]{64}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DomainPattern = new(
        "^[a-z][a-z0-9-]{0,31}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly SyncResponseMemo ResponseMemo = new(
        maxEntries: 64,
        maxBytes: 32 * 1024 * 1024);

    public static void MapSyncEndpoints(this WebApplication app)
    {
        app.MapGet(
                "/api/sync",
                (
                    HttpContext context,
                    string? appVersion,
                    string? cursor,
                    string? domains,
                    SyncDomainRegistry registry) =>
                    BuildSyncResult(
                        context,
                        appVersion,
                        cursor,
                        registry,
                        domains))
            .WithTags("Sync")
            .RequireRateLimiting("public");

        app.MapGet(
                "/api/sync/ws",
                async (
                    HttpContext context,
                    int? v,
                    SyncHintHub hub,
                    SyncHintPublisherService publisher) =>
                {
                    if (v is not (1 or 2))
                    {
                        context.Response.Headers.CacheControl =
                            "no-store";
                        return Results.BadRequest(
                            new { status = "invalid_sync_hint_version" });
                    }

                    if (!context.WebSockets.IsWebSocketRequest)
                        return Results.StatusCode(
                            StatusCodes.Status426UpgradeRequired);

                    await hub.AcceptAsync(
                        context,
                        v!.Value,
                        () => publisher.CreateHelloFrame(v.Value),
                        context.RequestAborted);
                    return Results.Empty;
                })
            .WithTags("Sync")
            .RequireRateLimiting("public");

        app.MapGet("/api/sync/offline/v1/{sha256}", (HttpContext context, string sha256, IOfflineShardBlobStore store) =>
                BuildOfflineShardResult(context, sha256, store))
            .WithTags("Sync").RequireRateLimiting("public");

        app.MapGet("/api/sync/subjects", (HttpContext context, string? appVersion, string? s, string? cursor,
            [Microsoft.AspNetCore.Mvc.FromServices] OfflineSubjectReadStore store, ILoggerFactory logs) => BuildSubjectsResult(context, appVersion, s, cursor, store, logs))
            .WithTags("Sync").RequireRateLimiting("public");

        app.MapGet(
                "/api/sync/artwork/{sha256}",
                (
                    HttpContext context,
                    string sha256,
                    ArtworkSyncStore store) =>
                    BuildArtworkResult(
                        context,
                        sha256,
                        store))
            .WithTags("Sync")
            .RequireRateLimiting("public");
    }

    internal static IResult BuildSyncResult(
        HttpContext context,
        string? appVersionText,
        string? cursorText,
        SyncDomainRegistry registry,
        string? domainsText = null)
    {
        if (!AppVersion.TryParse(
                appVersionText,
                out var appVersion))
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new { status = "invalid_app_version" },
                statusCode: StatusCodes.Status400BadRequest);
        }

        var domainsPresent = domainsText is not null;
        var requestedDomains = Array.Empty<string>();
        if (domainsPresent
            && !TryParseDomains(
                domainsText!,
                out requestedDomains))
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new { status = "invalid_sync_domains" },
                statusCode: StatusCodes.Status400BadRequest);
        }

        var parsedCursor = SyncCursor.Parse(cursorText);
        var resolved = registry.Resolve(appVersion);
        var selected = domainsPresent
            ? resolved
                .Where(pair =>
                    requestedDomains.Contains(
                        pair.Key,
                        StringComparer.Ordinal))
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal)
            : resolved
                .Where(pair =>
                    pair.Value.Registration.DefaultIncluded)
                .ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value,
                    StringComparer.Ordinal);
        var state = new SyncRequestState();
        var domainResponses = selected
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
                pair.Value.Handler.CreateResponse(parsedCursor, state))
            .ToArray();
        var domains = domainResponses.ToDictionary(
            response => response.DomainId,
            response => response.Payload,
            StringComparer.Ordinal);
        var responseCursor = domainsPresent
            ? BuildExtendedResponseCursor(
                parsedCursor,
                registry.RegisteredDomainIds,
                domainResponses)
            : SyncCursor.Create(
                domainResponses.Select(response =>
                    new KeyValuePair<string, string>(
                        response.DomainId,
                        $"{response.Epoch}.{response.Revision}")));
        var payload = new SyncResponse(
            1,
            appVersionText!,
            responseCursor,
            domains);
        var etagLines = new List<string>
        {
            appVersion.ToString(),
            registry.VersionRangeKey(selected),
            string.Join(
                '|',
                domainResponses.Select(response =>
                    $"{response.DomainId}:{response.SchemaVersion}:{response.Epoch}.{response.Revision}")),
            parsedCursor.Normalize(
                domainsPresent
                    ? registry.RegisteredDomainIds
                    : selected.Keys),
        };
        if (domainsPresent)
        {
            etagLines.Add(
                $"domains:{string.Join(',', requestedDomains)}");
        }

        var etagMaterial = string.Join(
            '\n',
            etagLines);
        var etag = "\"s1-"
                   + Convert.ToHexStringLower(
                       SHA256.HashData(
                           Encoding.UTF8.GetBytes(
                               etagMaterial)))
                   + "\"";
        SetSyncHeaders(context, etag);
        if (MatchesIfNoneMatch(
                context.Request.Headers.IfNoneMatch,
                etag))
        {
            return Results.StatusCode(
                StatusCodes.Status304NotModified);
        }

        var encoding =
            context.Response.Headers.ContentEncoding.ToString();
        var key = new SyncResponseMemoKey(etag, encoding);
        var json = ResponseMemo.GetOrAdd(
            key,
            () => JsonSerializer.SerializeToUtf8Bytes(
                payload,
                context.RequestServices
                    .GetService<IOptions<JsonOptions>>()
                    ?.Value.SerializerOptions
                    ?? new JsonSerializerOptions(
                        JsonSerializerDefaults.Web)));
        return Results.Bytes(
            json,
            "application/json; charset=utf-8");
    }

    internal static IResult BuildArtworkResult(
        HttpContext context,
        string? sha256,
        ArtworkSyncStore store)
    {
        if (string.IsNullOrEmpty(sha256)
            || !ObjectHashPattern.IsMatch(sha256))
        {
            return Results.StatusCode(
                StatusCodes.Status400BadRequest);
        }

        if (!store.TryResolveObject(
                sha256,
                out var artworkObject)
            || artworkObject is null)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }

        var etag = $"\"{sha256}\"";
        context.Response.Headers.CacheControl =
            ObjectCacheControl;
        context.Response.Headers.ETag = etag;
        context.Response.Headers["X-Content-Type-Options"] =
            "nosniff";
        if (MatchesIfNoneMatch(
                context.Request.Headers.IfNoneMatch,
                etag))
        {
            return Results.StatusCode(
                StatusCodes.Status304NotModified);
        }

        return Results.File(
            artworkObject.Path,
            artworkObject.ContentType,
            enableRangeProcessing: false);
    }

    internal static IResult BuildOfflineShardResult(HttpContext context, string? sha256, IOfflineShardBlobStore store)
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (!FileOfflineShardBlobStore.IsValidSha(sha256))
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { status = "invalid_offline_shard" }, statusCode: StatusCodes.Status400BadRequest);
        }
        if (!store.TryOpenRead(sha256!, out var stream, out var length) || stream is null)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.NotFound();
        }
        var etag = $"\"{sha256}\"";
        context.Response.Headers.CacheControl = ObjectCacheControl;
        context.Response.Headers.ETag = etag;
        context.Response.Headers.AcceptRanges = "none";
        if (MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, etag))
        {
            stream.Dispose();
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        context.Response.ContentLength = length;
        return Results.Stream(stream, "application/vnd.fst.offline+gzip", enableRangeProcessing: false);
    }

    internal static async Task<IResult> BuildSubjectsResult(HttpContext context, string? appVersionText, string? subjectsText,
        string? cursorText, OfflineSubjectReadStore store, ILoggerFactory logs)
        => await BuildSubjectsResult(context, appVersionText, subjectsText, cursorText, store.ReadAsync, logs);

    internal static async Task<IResult> BuildSubjectsResult(HttpContext context, string? appVersionText, string? subjectsText,
        string? cursorText, Func<IReadOnlyList<OfflineSubjectKey>, CancellationToken, Task<IReadOnlyDictionary<string, OfflineSubjectReadResult>>> read, ILoggerFactory logs)
    {
        if (!AppVersion.TryParse(appVersionText, out _))
            return SubjectsError(context, "invalid_app_version");
        if (string.IsNullOrEmpty(subjectsText) || subjectsText.Length > 400)
            return SubjectsError(context, "invalid_subjects");
        var tokens = subjectsText.Split(',');
        if (tokens.Length > 8)
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { status = "too_many_subjects", maxSubjects = 8 }, statusCode: 400);
        }
        var subjects = new List<OfflineSubjectKey>();
        foreach (var token in tokens)
            if (!OfflineSubjectKey.TryParse(token, out var subject) || subjects.Any(s => s.WireKey == token))
                return SubjectsError(context, "invalid_subjects");
            else subjects.Add(subject);
        var cursor = cursorText is { Length: > 4096 } ? SyncCursor.Empty : SyncCursor.Parse(cursorText);
        IReadOnlyDictionary<string, OfflineSubjectReadResult> rows;
        try { rows = await read(subjects, context.RequestAborted); }
        catch (Exception exception) when (exception is Npgsql.NpgsqlException or TimeoutException or System.IO.IOException)
        {
            logs.CreateLogger("OfflineSubjectReadStore").LogWarning(exception, "Subject sync snapshot unavailable.");
            rows = new Dictionary<string, OfflineSubjectReadResult>(StringComparer.Ordinal);
        }
        var ordered = subjects.OrderBy(s => s.WireKey, StringComparer.Ordinal);
        var manifests = ordered.ToDictionary(s => s.WireKey, s => OfflineSubjectManifestPolicy.Build(
            rows.TryGetValue(s.WireKey, out var row) ? row : null, cursor), StringComparer.Ordinal);
        var responseCursor = SyncCursor.Create(manifests.Where(s => s.Value.Status == "ready")
            .Select(s => new KeyValuePair<string, string>(s.Key, s.Value.Position!)));
        var options = context.RequestServices.GetService<IOptions<JsonOptions>>()?.Value.SerializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var body = JsonSerializer.SerializeToUtf8Bytes(new OfflineSubjectsResponse(1, appVersionText!, responseCursor, manifests), options);
        context.Response.Headers.Vary = "Accept-Encoding";
        if (manifests.Values.Any(m => m.Status == "unavailable"))
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(body, "application/json; charset=utf-8");
        }
        var etag = "\"s1-" + Convert.ToHexStringLower(SHA256.HashData(body)) + "\"";
        context.Response.Headers.CacheControl = "private, no-cache";
        context.Response.Headers.ETag = etag;
        if (MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, etag))
            return Results.StatusCode(304);
        return Results.Bytes(body, "application/json; charset=utf-8");
    }

    private static IResult SubjectsError(HttpContext context, string status)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { status }, statusCode: 400);
    }

    private static void SetSyncHeaders(
        HttpContext context,
        string etag)
    {
        context.Response.Headers.CacheControl =
            SyncCacheControl;
        context.Response.Headers.ETag = etag;
        context.Response.Headers.Vary = "Accept-Encoding";
    }

    private static bool TryParseDomains(
        string value,
        out string[] domains)
    {
        domains = Array.Empty<string>();
        if (value.Length is 0 or > 384)
            return false;
        var split = value.Split(',');
        if (split.Length is 0 or > 16
            || split.Any(
                token => token.Length == 0
                         || !DomainPattern.IsMatch(token)))
        {
            return false;
        }

        domains = split
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return true;
    }

    private static string BuildExtendedResponseCursor(
        SyncCursor cursor,
        IReadOnlyCollection<string> registeredDomainIds,
        IReadOnlyList<SyncDomainResponse> responses)
    {
        var positions = responses
            .Where(response => response.CursorAvailable)
            .ToDictionary(
                response => response.DomainId,
                response =>
                    $"{response.Epoch}.{response.Revision}",
                StringComparer.Ordinal);
        var echoed = 0;
        foreach (var domain in registeredDomainIds
                     .Order(StringComparer.Ordinal))
        {
            if (positions.ContainsKey(domain)
                || !cursor.TryGetPosition(domain, out var position))
            {
                continue;
            }

            if (echoed >= 16)
                continue;
            positions[domain] = position;
            if (SyncCursor.Create(positions).Length > 4096)
            {
                positions.Remove(domain);
                continue;
            }

            echoed++;
        }

        return SyncCursor.Create(positions);
    }

    private static bool MatchesIfNoneMatch(
        Microsoft.Extensions.Primitives.StringValues header,
        string etag)
    {
        return header
            .SelectMany(value =>
                (value ?? string.Empty).Split(
                    ',',
                    StringSplitOptions.TrimEntries
                    | StringSplitOptions.RemoveEmptyEntries))
            .Any(candidate =>
                candidate == "*"
                || string.Equals(
                    candidate,
                    etag,
                    StringComparison.Ordinal));
    }

    internal readonly record struct SyncResponseMemoKey(
        string ETag,
        string ContentEncoding);

    internal sealed class SyncResponseMemo
    {
        private readonly object _sync = new();
        private readonly int _maxEntries;
        private readonly long _maxBytes;
        private readonly Dictionary<
            SyncResponseMemoKey,
            LinkedListNode<SyncResponseMemoEntry>> _entries = new();
        private readonly LinkedList<SyncResponseMemoEntry> _lru = new();
        private long _bytes;

        internal SyncResponseMemo(int maxEntries, int maxBytes)
        {
            _maxEntries = maxEntries;
            _maxBytes = maxBytes;
        }

        internal byte[] GetOrAdd(
            SyncResponseMemoKey key,
            Func<byte[]> factory)
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var cached))
                {
                    _lru.Remove(cached);
                    _lru.AddFirst(cached);
                    return cached.Value.Json;
                }

                var json = factory();
                if (json.LongLength > _maxBytes)
                    return json;
                var node = _lru.AddFirst(
                    new SyncResponseMemoEntry(key, json));
                _entries[key] = node;
                _bytes += json.LongLength;
                while ((_entries.Count > _maxEntries
                        || _bytes > _maxBytes)
                       && _lru.Last is { } oldest)
                {
                    _lru.RemoveLast();
                    _entries.Remove(oldest.Value.Key);
                    _bytes -= oldest.Value.Json.LongLength;
                }

                return json;
            }
        }

        private sealed record SyncResponseMemoEntry(
            SyncResponseMemoKey Key,
            byte[] Json);
    }
}

/// <summary>Top-level v1 sync response.</summary>
public sealed record SyncResponse(
    int SyncVersion,
    string AppVersion,
    string Cursor,
    IReadOnlyDictionary<string, object> Domains);
