using FSTService.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace FSTService.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class PublicationRouteSurfaceContractTests
    : IClassFixture<ApiEndpointIntegrationTests.FstWebApplicationFactory>
{
    private readonly ApiEndpointIntegrationTests.FstWebApplicationFactory _factory;

    public PublicationRouteSurfaceContractTests(
        ApiEndpointIntegrationTests.FstWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void EveryPublicationBoundRouteHasExactlyOneSurfaceContract()
    {
        var routes = ApiPublicationEndpointDescriptions
            .Describe(_factory.Services.GetRequiredService<EndpointDataSource>())
            .Where(static route => route.Classification is PublicationBound)
            .SelectMany(route => route.HttpMethods.Select(method =>
                (Method: method, route.RoutePattern)))
            .ToArray();

        Assert.Equal(52, routes.Length);
        Assert.Equal(
            routes.Length,
            routes.Distinct().Count());

        foreach (var route in routes)
        {
            var contract = PublicationRouteSurfaceContractCatalog.Resolve(
                route.Method,
                route.RoutePattern);
            Assert.NotEmpty(contract.RequiredSurfaces);
        }
    }

    [Fact]
    public void Path_artifacts_remain_a_required_publication_surface()
    {
        Assert.Contains(
            FSTService.Persistence.PublicationSurfaceNames
                .PathArtifacts,
            PublicationRouteSurfaceContractCatalog
                .RequiredSurfaceNames);
        foreach (var route in new[]
                 {
                     (HttpMethods.Get,
                         "/api/leaderboard/{songId}/{instrument}"),
                     (HttpMethods.Get,
                         "/api/player/{accountId}"),
                     (HttpMethods.Get,
                         "/api/rankings/{instrument}"),
                 })
        {
            Assert.Contains(
                FSTService.Persistence.PublicationSurfaceNames
                    .PathArtifacts,
                PublicationRouteSurfaceContractCatalog
                    .Resolve(route.Item1, route.Item2)
                    .RequiredSurfaces);
        }
    }

    [Fact]
    public void ContractValidationRejectsDuplicateDefinitions()
    {
        var contracts = PublicationRouteSurfaceContractCatalog.Routes
            .Append(PublicationRouteSurfaceContractCatalog.Routes[0]);

        var failures =
            PublicationRouteSurfaceContractCatalog.GetValidationFailures(
                ApiPublicationRouteCatalog.Routes,
                contracts);

        Assert.Contains(
            failures,
            static failure => failure.StartsWith(
                "Duplicate surface contract",
                StringComparison.Ordinal));
    }

    [Fact]
    public void ContractValidationRejectsUnmappedPublicationRoute()
    {
        var contracts = PublicationRouteSurfaceContractCatalog.Routes
            .Skip(1);

        var failures =
            PublicationRouteSurfaceContractCatalog.GetValidationFailures(
                ApiPublicationRouteCatalog.Routes,
                contracts);

        Assert.Contains(
            failures,
            static failure => failure.Contains(
                "has no surface contract",
                StringComparison.Ordinal));
    }

    [Fact]
    public void ContractValidationRejectsInvalidFamiliesAndSurfaces()
    {
        var invalid = PublicationRouteSurfaceContractCatalog.Routes
            .Skip(4)
            .Append(new PublicationRouteSurfaceContract(
                HttpMethods.Get,
                "/api/unknown-family",
                "does-not-exist",
                [FSTService.Persistence.PublicationSurfaceNames.SongCatalog]))
            .Append(new PublicationRouteSurfaceContract(
                HttpMethods.Get,
                "/api/empty-surfaces",
                "shop",
                []))
            .Append(new PublicationRouteSurfaceContract(
                HttpMethods.Get,
                "/api/duplicate-surface",
                "shop",
                [
                    FSTService.Persistence.PublicationSurfaceNames.SongCatalog,
                    FSTService.Persistence.PublicationSurfaceNames.SongCatalog,
                ]))
            .Append(new PublicationRouteSurfaceContract(
                HttpMethods.Get,
                "/api/unknown-surface",
                "shop",
                ["not_a_real_surface"]));

        var failures =
            PublicationRouteSurfaceContractCatalog.GetValidationFailures(
                ApiPublicationRouteCatalog.Routes,
                invalid);

        Assert.Contains(failures, static f => f.Contains("unknown family", StringComparison.Ordinal));
        Assert.Contains(failures, static f => f.Contains("has no required surfaces", StringComparison.Ordinal));
        Assert.Contains(failures, static f => f.Contains("repeats surface", StringComparison.Ordinal));
        Assert.Contains(failures, static f => f.Contains("unknown surface", StringComparison.Ordinal));
        Assert.Contains(failures, static f => f.Contains("does not match family", StringComparison.Ordinal));
    }

    [Fact]
    public void ContractValidationRejectsStaleDefinition()
    {
        var contracts = PublicationRouteSurfaceContractCatalog.Routes
            .Append(new PublicationRouteSurfaceContract(
                HttpMethods.Get,
                "/api/stale-publication-contract",
                "account-identity",
                [FSTService.Persistence.PublicationSurfaceNames.AccountNames]));

        var failures =
            PublicationRouteSurfaceContractCatalog.GetValidationFailures(
                ApiPublicationRouteCatalog.Routes,
                contracts);

        Assert.Contains(
            failures,
            static failure => failure.Contains(
                "has no PublicationBound route",
                StringComparison.Ordinal));
    }
}
