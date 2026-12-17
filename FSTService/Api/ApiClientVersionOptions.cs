using FSTService.Sync;
using Microsoft.Extensions.Options;

namespace FSTService.Api;

/// <summary>Configuration for optional client app-version gating across API routes.</summary>
public sealed class ApiClientVersionOptions
{
    public const string Section = "ApiVersioning";

    /// <summary>
    /// Optional global minimum supported client version for callers that supply
    /// <c>appVersion</c>. Null disables version gating.
    /// </summary>
    public string? MinSupportedAppVersion { get; set; }

    /// <summary>
    /// Optional per-route-prefix minimum versions (for example
    /// <c>"/api/rankings": "2612.20.01"</c>).
    /// </summary>
    public Dictionary<string, string>? RouteMinAppVersions { get; set; }
}

/// <summary>Validated, immutable lookup for minimum supported client versions.</summary>
public sealed class ApiClientVersionPolicy
{
    private readonly (AppVersion Version, string Raw)? _globalMinimum;
    private readonly (string Prefix, AppVersion Version, string Raw)[] _routeMinimums;

    public ApiClientVersionPolicy(
        IOptions<ApiClientVersionOptions> options)
        : this(options.Value)
    {
    }

    public ApiClientVersionPolicy(ApiClientVersionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.MinSupportedAppVersion))
        {
            var raw = options.MinSupportedAppVersion.Trim();
            if (!AppVersion.TryParse(raw, out var parsed))
            {
                throw new InvalidOperationException(
                    $"Invalid {ApiClientVersionOptions.Section}:MinSupportedAppVersion '{options.MinSupportedAppVersion}'.");
            }

            _globalMinimum = (parsed, raw);
        }

        var routes = new List<(string Prefix, AppVersion Version, string Raw)>();
        if (options.RouteMinAppVersions is { Count: > 0 })
        {
            foreach (var (rawPrefix, rawVersion) in options.RouteMinAppVersions)
            {
                var prefix = rawPrefix.Trim().TrimEnd('/');
                if (string.IsNullOrEmpty(prefix)
                    || !prefix.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Invalid {ApiClientVersionOptions.Section}:RouteMinAppVersions key '{rawPrefix}'.");
                }

                var versionText = rawVersion?.Trim();
                if (!AppVersion.TryParse(versionText, out var parsed))
                {
                    throw new InvalidOperationException(
                        $"Invalid {ApiClientVersionOptions.Section}:RouteMinAppVersions version '{rawVersion}' for '{rawPrefix}'.");
                }

                routes.Add((prefix, parsed, versionText!));
            }
        }

        _routeMinimums = routes.ToArray();
    }

    /// <summary>
    /// Returns the strictest configured minimum version applicable to <paramref name="path"/>,
    /// or null when no minimum applies.
    /// </summary>
    public (AppVersion Version, string Raw)? ResolveMinimumVersion(
        PathString path)
    {
        var best = _globalMinimum;
        var pathValue = path.Value;
        if (string.IsNullOrEmpty(pathValue))
            return best;

        foreach (var entry in _routeMinimums)
        {
            if (!MatchesPrefix(pathValue, entry.Prefix))
                continue;
            if (!best.HasValue || entry.Version > best.Value.Version)
                best = (entry.Version, entry.Raw);
        }

        return best;
    }

    private static bool MatchesPrefix(string path, string prefix)
    {
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        return path.Length == prefix.Length || path[prefix.Length] == '/';
    }
}
