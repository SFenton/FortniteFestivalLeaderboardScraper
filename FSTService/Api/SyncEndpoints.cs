using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FSTService.Sync;
using FSTService.Sync.Artwork;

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
        "public, max-age=60, stale-while-revalidate=300";
    private const string ObjectCacheControl =
        "public, max-age=31536000, immutable";
    private static readonly Regex ObjectHashPattern = new(
        "^[0-9a-f]{64}$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static void MapSyncEndpoints(this WebApplication app)
    {
        app.MapGet(
                "/api/sync",
                (
                    HttpContext context,
                    string? appVersion,
                    string? cursor,
                    SyncDomainRegistry registry) =>
                    BuildSyncResult(
                        context,
                        appVersion,
                        cursor,
                        registry))
            .WithTags("Sync")
            .RequireRateLimiting("public");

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
        SyncDomainRegistry registry)
    {
        context.Response.Headers.Vary = "Accept-Encoding";
        if (!AppVersion.TryParse(
                appVersionText,
                out var appVersion))
        {
            return Results.Json(
                new { status = "invalid_app_version" },
                statusCode: StatusCodes.Status400BadRequest);
        }

        var parsedCursor = SyncCursor.Parse(cursorText);
        var resolved = registry.Resolve(appVersion);
        var domainResponses = resolved
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
                pair.Value.Handler.CreateResponse(parsedCursor))
            .ToArray();
        var domains = domainResponses.ToDictionary(
            response => response.DomainId,
            response => response.Payload,
            StringComparer.Ordinal);
        var responseCursor = SyncCursor.Create(
            domainResponses.Select(response =>
                new KeyValuePair<string, string>(
                    response.DomainId,
                    $"{response.Epoch}.{response.Revision}")));
        var payload = new SyncResponse(
            1,
            appVersionText!,
            responseCursor,
            domains);
        var etagMaterial = string.Join(
            '\n',
            appVersion.ToString(),
            registry.VersionRangeKey(resolved),
            string.Join(
                '|',
                domainResponses.Select(response =>
                    $"{response.DomainId}:{response.SchemaVersion}:{response.Epoch}.{response.Revision}")),
            parsedCursor.Normalize(resolved.Keys));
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

        return Results.Json(payload);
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

    private static void SetSyncHeaders(
        HttpContext context,
        string etag)
    {
        context.Response.Headers.CacheControl =
            SyncCacheControl;
        context.Response.Headers.ETag = etag;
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
}

/// <summary>Top-level v1 sync response.</summary>
public sealed record SyncResponse(
    int SyncVersion,
    string AppVersion,
    string Cursor,
    IReadOnlyDictionary<string, object> Domains);
