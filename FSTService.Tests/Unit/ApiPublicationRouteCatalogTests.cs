using FSTService.Api;
using Microsoft.AspNetCore.Http;

namespace FSTService.Tests.Unit;

public sealed class ApiPublicationRouteCatalogTests
{
    [Theory]
    [InlineData("/api/sync")]
    [InlineData("/api/sync/subjects")]
    [InlineData("/api/sync/artwork/{sha256}")]
    [InlineData("/api/sync/offline/v1/{sha256}")]
    [InlineData("/api/sync/ws")]
    public void Sync_routes_are_operational(
        string routePattern)
    {
        var classification = ApiPublicationRouteCatalog.Resolve(
            HttpMethods.Get,
            routePattern);

        Assert.IsType<OperationalLive>(classification);
    }

    [Fact]
    public void Sync_routes_are_registered_exactly_once()
    {
        var routes = ApiPublicationRouteCatalog.Routes
            .Where(route =>
                route.RoutePattern == "/api/sync"
                || route.RoutePattern.StartsWith(
                    "/api/sync/",
                    StringComparison.Ordinal))
            .ToArray();

        Assert.Equal(5, routes.Length);
        Assert.All(
            routes,
            route => Assert.Single(route.HttpMethods));
    }
}
