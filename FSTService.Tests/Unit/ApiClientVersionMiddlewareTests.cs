using System.Text.Json;
using FSTService.Api;
using FSTService.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class ApiClientVersionMiddlewareTests
{
    [Fact]
    public async Task Subjects_malformed_versions_fall_through_but_valid_old_versions_are_426()
    {
        var policy = new ApiClientVersionPolicy(new ApiClientVersionOptions { MinSupportedAppVersion = "2.0" });
        var called = false;
        var middleware = new ApiClientVersionMiddleware(context => { called = true; return Task.CompletedTask; }, policy, NullLogger<ApiClientVersionMiddleware>.Instance);
        await middleware.InvokeAsync(CreateContext("/api/sync/subjects", "?appVersion=bad"));
        Assert.True(called);
        called = false;
        var old = CreateContext("/api/sync/subjects", "?appVersion=1.0");
        await middleware.InvokeAsync(old);
        Assert.False(called); Assert.Equal(426, old.Response.StatusCode);
    }

    [Fact]
    public async Task Omitting_appVersion_passes_through_even_when_minimum_configured()
    {
        var policy = new ApiClientVersionPolicy(
            new ApiClientVersionOptions
            {
                MinSupportedAppVersion = "2612.20.01",
            });
        var nextCalled = false;
        AppVersion? observed = null;
        var middleware = new ApiClientVersionMiddleware(
            context =>
            {
                nextCalled = true;
                observed = context.GetClientAppVersion();
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            policy,
            NullLogger<ApiClientVersionMiddleware>.Instance);
        var context = CreateContext("/api/songs");

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Null(observed);
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("/api/songs")]
    [InlineData("/api/shop")]
    [InlineData("/api/publication")]
    [InlineData("/api/features")]
    [InlineData("/api/service-info")]
    [InlineData("/api/version")]
    [InlineData("/api/account/search")]
    [InlineData("/api/bands/search")]
    [InlineData("/api/player/abc123")]
    [InlineData("/api/rankings/Solo_Guitar")]
    [InlineData("/api/leaderboard/song-1/Solo_Guitar")]
    [InlineData("/api/paths/song-1/Solo_Guitar/Expert/data")]
    [InlineData("/api/feedback")]
    public async Task Valid_appVersion_attaches_version_on_every_callable_api(
        string path)
    {
        var policy = new ApiClientVersionPolicy(
            new ApiClientVersionOptions
            {
                MinSupportedAppVersion = "2612.15.01",
            });
        AppVersion? observed = null;
        var middleware = new ApiClientVersionMiddleware(
            context =>
            {
                observed = context.GetClientAppVersion();
                context.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            policy,
            NullLogger<ApiClientVersionMiddleware>.Instance);
        var context = CreateContext(path, "?appVersion=2612.15.01");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.True(observed.HasValue);
        Assert.Equal(2612, observed.Value.Major);
        Assert.Equal(15, observed.Value.Minor);
        Assert.Equal(1, observed.Value.Patch);
    }

    [Theory]
    [InlineData("?appVersion=")]
    [InlineData("?appVersion=not-a-version")]
    [InlineData("?appVersion=1.2&appVersion=1.3")]
    public async Task Malformed_appVersion_returns_400_structured_unexpected_action(
        string query)
    {
        var middleware = new ApiClientVersionMiddleware(
            _ => throw new InvalidOperationException("Should not invoke next"),
            new ApiClientVersionPolicy(new ApiClientVersionOptions()),
            NullLogger<ApiClientVersionMiddleware>.Instance);
        var context = CreateContext("/api/songs", query);

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        using var doc = ReadJson(context);
        Assert.Equal(ApiErrorCodes.InvalidAppVersion, doc.RootElement.GetProperty("errorCode").GetInt32());
        Assert.Equal(ApiErrorKeys.InvalidAppVersion, doc.RootElement.GetProperty("errorKey").GetString());
        Assert.Equal(ApiErrorActions.ShowUnexpectedError, doc.RootElement.GetProperty("action").GetString());
        Assert.False(doc.RootElement.TryGetProperty("minAppVersion", out _));
    }

    [Fact]
    public async Task Outdated_appVersion_returns_426_structured_update_app_action()
    {
        var policy = new ApiClientVersionPolicy(
            new ApiClientVersionOptions
            {
                MinSupportedAppVersion = "2612.10.01",
                RouteMinAppVersions = new Dictionary<string, string>
                {
                    ["/api/rankings"] = "2612.20.01",
                },
            });
        var middleware = new ApiClientVersionMiddleware(
            _ => throw new InvalidOperationException("Should not invoke next"),
            policy,
            NullLogger<ApiClientVersionMiddleware>.Instance);

        var rankings = CreateContext("/api/rankings/Solo_Guitar", "?appVersion=2612.15.01");
        await middleware.InvokeAsync(rankings);

        Assert.Equal(StatusCodes.Status426UpgradeRequired, rankings.Response.StatusCode);
        Assert.Equal("no-store", rankings.Response.Headers.CacheControl.ToString());
        using var doc = ReadJson(rankings);
        Assert.Equal(ApiErrorCodes.AppUpdateRequired, doc.RootElement.GetProperty("errorCode").GetInt32());
        Assert.Equal(ApiErrorKeys.AppUpdateRequired, doc.RootElement.GetProperty("errorKey").GetString());
        Assert.Equal(ApiErrorActions.UpdateApp, doc.RootElement.GetProperty("action").GetString());
        Assert.Equal("2612.20.01", doc.RootElement.GetProperty("minAppVersion").GetString());
    }

    [Fact]
    public async Task Unhandled_exception_returns_500_structured_unexpected_action()
    {
        var middleware = new ApiClientVersionMiddleware(
            _ => throw new InvalidOperationException("boom"),
            new ApiClientVersionPolicy(new ApiClientVersionOptions()),
            NullLogger<ApiClientVersionMiddleware>.Instance);
        var context = CreateContext("/api/shop", "?appVersion=2612.15.01");

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        using var doc = ReadJson(context);
        Assert.Equal(ApiErrorCodes.UnexpectedError, doc.RootElement.GetProperty("errorCode").GetInt32());
        Assert.Equal(ApiErrorKeys.UnexpectedError, doc.RootElement.GetProperty("errorKey").GetString());
        Assert.Equal(ApiErrorActions.ShowUnexpectedError, doc.RootElement.GetProperty("action").GetString());
    }

    [Fact]
    public void Cache_policy_ignores_appVersion_query_for_keys_and_freeze_plans()
    {
        var withoutVersion = CreateContext(
            "/api/rankings/Solo_Guitar",
            "?rankBy=adjusted&page=1&pageSize=50");
        var withVersion = CreateContext(
            "/api/rankings/Solo_Guitar",
            "?rankBy=adjusted&page=1&pageSize=50&appVersion=2612.15.01");
        var endpoint = new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(PublicationBound.Instance),
            "rankings");
        withoutVersion.SetEndpoint(endpoint);
        withVersion.SetEndpoint(endpoint);

        Assert.Equal(
            PublicApiResponseCachePolicy.BuildCacheKey(withoutVersion.Request),
            PublicApiResponseCachePolicy.BuildCacheKey(withVersion.Request));
        Assert.True(PublicApiResponseCachePolicy.TryCreateRequestPlan(
            withVersion,
            out var plan));
        Assert.True(plan.FreezeCritical);
    }

    [Fact]
    public void Invalid_configured_minimum_version_fails_fast()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new ApiClientVersionPolicy(
                new ApiClientVersionOptions
                {
                    MinSupportedAppVersion = "bad",
                }));
        Assert.Throws<InvalidOperationException>(() =>
            new ApiClientVersionPolicy(
                new ApiClientVersionOptions
                {
                    RouteMinAppVersions = new Dictionary<string, string>
                    {
                        ["/healthz"] = "1.0.0",
                    },
                }));
    }

    private static DefaultHttpContext CreateContext(
        string path,
        string? query = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        if (!string.IsNullOrEmpty(query))
            context.Request.QueryString = new QueryString(query);
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static JsonDocument ReadJson(DefaultHttpContext context)
    {
        context.Response.Body.Position = 0;
        return JsonDocument.Parse(context.Response.Body);
    }
}
