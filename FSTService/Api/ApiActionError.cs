using System.Text.Json;
using System.Text.Json.Serialization;

namespace FSTService.Api;

/// <summary>Stable numeric error codes for actionable API error payloads.</summary>
public static class ApiErrorCodes
{
    public const int UnexpectedError = 1000;
    public const int InvalidAppVersion = 1001;
    public const int AppUpdateRequired = 2001;
}

/// <summary>Stable machine-readable error keys interpreted by client releases.</summary>
public static class ApiErrorKeys
{
    public const string UnexpectedError = "unexpected_error";
    public const string InvalidAppVersion = "invalid_app_version";
    public const string AppUpdateRequired = "app_update_required";
}

/// <summary>Stable client action types indicating what UX flow the app should present.</summary>
public static class ApiErrorActions
{
    public const string ShowUnexpectedError = "show_unexpected_error";
    public const string UpdateApp = "update_app";
}

/// <summary>
/// Structured error body containing only numeric codes, keys, and action types so
/// client app releases own user-facing copy and recovery UX.
/// </summary>
public sealed record ApiActionErrorResponse(
    int ErrorCode,
    string ErrorKey,
    string Action,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? MinAppVersion = null)
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(JsonSerializerDefaults.Web);

    public static ApiActionErrorResponse UnexpectedError() =>
        new(
            ApiErrorCodes.UnexpectedError,
            ApiErrorKeys.UnexpectedError,
            ApiErrorActions.ShowUnexpectedError);

    public static ApiActionErrorResponse InvalidAppVersion() =>
        new(
            ApiErrorCodes.InvalidAppVersion,
            ApiErrorKeys.InvalidAppVersion,
            ApiErrorActions.ShowUnexpectedError);

    public static ApiActionErrorResponse AppUpdateRequired(
        string minAppVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(minAppVersion);
        return new(
            ApiErrorCodes.AppUpdateRequired,
            ApiErrorKeys.AppUpdateRequired,
            ApiErrorActions.UpdateApp,
            minAppVersion);
    }

    public static async Task WriteAsync(
        HttpContext context,
        int statusCode,
        ApiActionErrorResponse payload,
        CancellationToken cancellationToken = default)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json; charset=utf-8";
        await JsonSerializer.SerializeAsync(
            context.Response.Body,
            payload,
            SerializerOptions,
            cancellationToken);
    }
}
