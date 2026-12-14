using System.Net;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Tests.Integration;

[Collection(ApiIntegrationCollection.Name)]
public sealed class PublicReadResilienceIntegrationTests
    : IClassFixture<ApiEndpointIntegrationTests.FstWebApplicationFactory>
{
    private readonly ApiEndpointIntegrationTests.FstWebApplicationFactory
        _factory;

    public PublicReadResilienceIntegrationTests(
        ApiEndpointIntegrationTests.FstWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task NormalFreezeAndCandidateProjectionDoNotCreate503s()
    {
        var client = _factory.CreateClient();
        var metaDb = _factory.Services
            .GetRequiredService<IMetaDatabase>();
        var builder = _factory.Services
            .GetRequiredService<BandCurrentProjectionBuilder>();
        await builder.EnsureSchemaAsync();
        await builder.RefreshScopesAsync(
            [],
            new BandCurrentProjectionRebuildOptions
            {
                PublishOnSuccess = false,
            });

        var freezeScrapeId = metaDb.StartScrapeRun();
        metaDb.SetPublicReadFreeze(
            true,
            scrapeId: freezeScrapeId,
            reason: "scrape");
        try
        {
            var routes = new[]
            {
                "/api/player/cold-player/rivals",
                "/api/player/cold-player/rivals/suggestions",
                "/api/player/cold-player/rivals/all",
                "/api/player/cold-player/rivals/Solo_Guitar",
                "/api/player/cold-player/rivals/Solo_Guitar/cold-rival?includeGaps=true",
                "/api/rankings/bands/Band_Duets/cold-team/songs",
                "/api/rankings/bands/Band_Duets/cold-team/song-rows",
                "/api/rankings/bands/Band_Duets/cold-team/history",
                "/api/leaderboard/testSong1/bands/Band_Duets?accountId=cold-player",
                "/api/player/cold-player/bands?teamKey=cold-team",
                "/api/songs",
            };

            foreach (var route in routes)
            {
                using var response =
                    await client.GetAsync(route);
                Assert.NotEqual(
                    HttpStatusCode.ServiceUnavailable,
                    response.StatusCode);
            }

            foreach (var route in new[]
            {
                "/api/player/cold-player/leaderboard-rivals/Solo_Guitar",
                "/api/player/cold-player/leaderboard-rivals/Solo_Guitar/cold-rival",
            })
            {
                using var response =
                    await client.GetAsync(route);
                Assert.Equal(
                    HttpStatusCode.ServiceUnavailable,
                    response.StatusCode);
            }
        }
        finally
        {
            metaDb.SetPublicReadFreeze(false);
        }
    }

    [Fact]
    public async Task ReadClassHeadersDistinguishPathsAndSongs()
    {
        var client = _factory.CreateClient();
        var options = _factory.Services
            .GetRequiredService<IOptions<ScraperOptions>>()
            .Value;
        var pathDirectory = Path.Combine(
            options.DataDirectory,
            "paths",
            "resilience-path-song",
            "generations",
            "resilience-generation",
            "Solo_Guitar");
        Directory.CreateDirectory(pathDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(pathDirectory, "expert.png"),
            [137, 80, 78, 71, 13, 10, 26, 10]);
        await File.WriteAllTextAsync(
            Path.Combine(pathDirectory, "expert.json"),
            "{}");
        var dataSource = _factory.Services
            .GetRequiredService<NpgsqlDataSource>();
        await using (var connection =
                     await dataSource.OpenConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO songs (song_id, title)
                VALUES ('resilience-path-song', 'Resilience Path Song')
                ON CONFLICT (song_id) DO NOTHING
                """;
            await command.ExecuteNonQueryAsync();
        }
        var pathStore = _factory.Services
            .GetRequiredService<PathDataStore>();
        pathStore.UpdateMaxScores(
            "resilience-path-song",
            new SongMaxScores
            {
                MaxLeadScore = 100000,
                ArtifactGenerationId =
                    "resilience-generation",
                ExpectedInstruments = ["Solo_Guitar"],
            },
            datFileHash: "harness");

        using var pathResponse = await client.GetAsync(
            "/api/paths/resilience-path-song/Solo_Guitar/expert" +
            "?generationId=resilience-generation");
        Assert.Equal(HttpStatusCode.OK, pathResponse.StatusCode);
        Assert.Equal(
            "operational",
            pathResponse.Headers.GetValues(
                "X-FST-Read-Class").Single());
        Assert.Equal(
            "public, max-age=31536000, immutable",
            pathResponse.Headers.CacheControl?.ToString());
        Assert.False(
            pathResponse.Headers.Contains(
                "X-FST-Publication-Id"));

        using var songsResponse = await client.GetAsync(
            "/api/songs");
        Assert.Equal(HttpStatusCode.OK, songsResponse.StatusCode);
        Assert.Equal(
            "operational",
            songsResponse.Headers.GetValues(
                "X-FST-Read-Class").Single());

        using var bandSongsResponse = await client.GetAsync(
            "/api/rankings/bands/Band_Duets/cold-team/songs");
        Assert.Equal(HttpStatusCode.OK, bandSongsResponse.StatusCode);
        Assert.Equal(
            "publication",
            bandSongsResponse.Headers.GetValues(
                "X-FST-Read-Class").Single());
        Assert.Contains(
            "no-store",
            bandSongsResponse.Headers.CacheControl?.ToString());

        using var bandRowsResponse = await client.GetAsync(
            "/api/rankings/bands/Band_Duets/cold-team/song-rows");
        Assert.Equal(HttpStatusCode.OK, bandRowsResponse.StatusCode);
        Assert.Contains(
            "no-store",
            bandRowsResponse.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task RegisteredUnpublishedPlayerReturns202DuringFreeze()
    {
        var accountId =
            $"resilience-unpublished-{Guid.NewGuid():N}";
        var metaDb = _factory.Services
            .GetRequiredService<IMetaDatabase>();
        metaDb.RegisterUser(
            $"resilience-device-{Guid.NewGuid():N}",
            accountId);
        var freezeScrapeId = metaDb.StartScrapeRun();
        metaDb.SetPublicReadFreeze(
            true,
            scrapeId: freezeScrapeId,
            reason: "post-process");
        try
        {
            using var response = await _factory
                .CreateClient()
                .GetAsync($"/api/player/{accountId}");
            Assert.Equal(
                HttpStatusCode.Accepted,
                response.StatusCode);
        }
        finally
        {
            metaDb.SetPublicReadFreeze(false);
        }
    }
}
