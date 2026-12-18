using FSTService.Sync;

namespace FSTService.Api;

/// <summary>
/// Parses optional <c>appVersion</c> query parameters across callable <c>/api/*</c>
/// routes, enforces configured minimum versions with structured action-error JSON,
/// and converts unhandled API exceptions into structured unexpected-error JSON.
/// </summary>
public sealed class ApiClientVersionMiddleware
{
    public const string AppVersionQueryParameter = "appVersion";
    private static readonly object ClientAppVersionItemKey = new();

    private readonly RequestDelegate _next;
    private readonly ApiClientVersionPolicy _policy;
    private readonly ILogger<ApiClientVersionMiddleware> _log;

    public ApiClientVersionMiddleware(
        RequestDelegate next,
        ApiClientVersionPolicy policy,
        ILogger<ApiClientVersionMiddleware> log)
    {
        _next = next;
        _policy = policy;
        _log = log;
    }

    public static AppVersion? GetClientAppVersion(HttpContext context) =>
        context.Items.TryGetValue(ClientAppVersionItemKey, out var value)
        && value is AppVersion version
            ? version
            : null;

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments(
                "/api",
                StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments(
                "/api/sync/artwork",
                StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments(
                "/api/sync/offline/v1",
                StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        var isSyncManifest = string.Equals(path.Value, "/api/sync", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.Value, "/api/sync/subjects", StringComparison.OrdinalIgnoreCase);

        if (context.Request.Query.TryGetValue(
                AppVersionQueryParameter,
                out var rawValues))
        {
            if (rawValues.Count != 1
                || !AppVersion.TryParse(rawValues[0], out var parsed))
            {
                if (!isSyncManifest)
                {
                    await ApiActionErrorResponse.WriteAsync(
                        context,
                        StatusCodes.Status400BadRequest,
                        ApiActionErrorResponse.InvalidAppVersion(),
                        context.RequestAborted);
                    return;
                }
            }
            else
            {
                context.Items[ClientAppVersionItemKey] = parsed;
                var minimum = _policy.ResolveMinimumVersion(path);
                if (minimum.HasValue && parsed < minimum.Value.Version)
                {
                    await ApiActionErrorResponse.WriteAsync(
                        context,
                        StatusCodes.Status426UpgradeRequired,
                        ApiActionErrorResponse.AppUpdateRequired(
                            minimum.Value.Raw),
                        context.RequestAborted);
                    return;
                }
            }
        }

        try
        {
            await _next(context);
        }
        catch (OperationCanceledException)
            when (context.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            _log.LogError(
                exception,
                "Unhandled exception on {Method} {Path}",
                context.Request.Method,
                path);
            await ApiActionErrorResponse.WriteAsync(
                context,
                StatusCodes.Status500InternalServerError,
                ApiActionErrorResponse.UnexpectedError(),
                context.RequestAborted);
        }
    }
}

public static class ApiClientVersionHttpContextExtensions
{
    /// <summary>Returns the validated optional <c>appVersion</c> sent by the client, if any.</summary>
    public static AppVersion? GetClientAppVersion(this HttpContext context) =>
        ApiClientVersionMiddleware.GetClientAppVersion(context);
}
