using System.Text;
using System.Text.Json;
using FortniteFestival.Core;
using FortniteFestival.Core.Services;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Tests.Unit;

public sealed class PublicationBoundSongsCacheTests : IDisposable
{
    private readonly InMemoryMetaDatabase _fixture = new();

    private MetaDatabase Db => _fixture.Db;
    private NpgsqlDataSource DataSource => _fixture.DataSource;

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task Live_prime_uses_live_catalog_and_scores_during_freeze()
    {
        var publication = await PublishAsync("song-a");
        ExecuteNonQuery(
            """
            UPDATE songs
            SET max_lead_score = 777777,
                path_generation_revision =
                    path_generation_revision + 1,
                path_artifact_generation_id = 'live-generation'
            WHERE song_id = 'song-a'
            """);
        Db.SetPublicReadFreeze(
            true,
            publication.ScrapeId,
            "candidate scrape");

        var cache = new SongsCacheService(
            () => Db.GetPublicationPointerState()
                .CurrentPublicationId);
        cache.Prime(
            CreateFestivalService("song-a", "song-b"),
            CreateStore(usePublicationArtifacts: true),
            Db,
            CreateLeaderboardPersistence(),
            CreatePrecomputer(),
            new JsonSerializerOptions(
                JsonSerializerDefaults.Web));

        using var document =
            JsonDocument.Parse(cache.Get()!.Value.Json);
        var songs = document.RootElement
            .GetProperty("songs")
            .EnumerateArray()
            .ToArray();
        Assert.Equal(
            ["song-a", "song-b"],
            songs.Select(song =>
                song.GetProperty("songId").GetString()));
        Assert.Equal(
            777777,
            songs[0].GetProperty("maxScores")
                .GetProperty("Solo_Guitar")
                .GetInt32());
        Assert.Equal(
            "live-generation",
            songs[0].GetProperty("pathArtifactGenerationId")
                .GetString());
        Assert.All(
            songs,
            static song =>
                Assert.False(
                    song.TryGetProperty(
                        "awaitingPublication",
                        out _)));
        Assert.Null(
            Db.GetCurrentCachedResponse(
                PublicationApiCacheKeys.Songs));
    }

    [Fact]
    public async Task Published_population_tiers_are_loaded_for_service_role()
    {
        var publication = await PublishAsync("song-a");
        StoreCacheRow(
            publication.PublicationId,
            PublicationApiCacheKeys.PopulationTiers,
            """
            [{"songId":"song-a","instrument":"Solo_Guitar",
              "data":{"bc":9,"t":[{"l":-5.0,"t":4}]}}]
            """u8.ToArray());

        var tiers = CreatePrecomputer().GetPopulationTiers();

        var data = Assert.Contains(
            ("song-a", "Solo_Guitar"),
            tiers!);
        Assert.Equal(9, data.BaseCount);
        Assert.Equal(4, Assert.Single(data.Tiers).Total);
    }

    [Fact]
    public async Task Legacy_songs_cache_is_rollout_fallback_for_population_tiers()
    {
        var publication = await PublishAsync("song-a");
        StoreCacheRow(
            publication.PublicationId,
            PublicationApiCacheKeys.Songs,
            """
            {"count":1,"songs":[{
              "songId":"song-a",
              "populationTiers":{
                "Solo_Guitar":{"bc":7,"t":[{"l":-4.0,"t":3}]}
              }
            }]}
            """u8.ToArray());

        var tiers = CreatePrecomputer().GetPopulationTiers();

        var data = Assert.Contains(
            ("song-a", "Solo_Guitar"),
            tiers!);
        Assert.Equal(7, data.BaseCount);
        Assert.Equal(-4.0, Assert.Single(data.Tiers).Leeway);
    }

    [Fact]
    public async Task Published_population_tiers_cache_is_only_reloaded_after_invalidation()
    {
        var publication = await PublishAsync("song-a");
        StoreCacheRow(
            publication.PublicationId,
            PublicationApiCacheKeys.PopulationTiers,
            PopulationTierJson(1));
        var precomputer = CreatePrecomputer();

        Assert.Equal(
            1,
            precomputer.GetPopulationTiers()![
                    ("song-a", "Solo_Guitar")]
                .BaseCount);
        StoreCacheRow(
            publication.PublicationId,
            PublicationApiCacheKeys.PopulationTiers,
            PopulationTierJson(2));
        Assert.Equal(
            1,
            precomputer.GetPopulationTiers()![
                    ("song-a", "Solo_Guitar")]
                .BaseCount);

        precomputer.InvalidatePublishedPopulationTiersCache();

        Assert.Equal(
            2,
            precomputer.GetPopulationTiers()![
                    ("song-a", "Solo_Guitar")]
                .BaseCount);
    }

    [Fact]
    public async Task Population_tiers_reload_when_publication_advances()
    {
        var firstPublication =
            await PublishAsync("song-a");
        StoreCacheRow(
            firstPublication.PublicationId,
            PublicationApiCacheKeys.PopulationTiers,
            PopulationTierJson(1));
        var precomputer = CreatePrecomputer();
        Assert.Equal(
            1,
            precomputer.GetPopulationTiers()![
                    ("song-a", "Solo_Guitar")]
                .BaseCount);

        var secondPublication =
            await PublishAsync("song-a");
        Assert.NotEqual(
            firstPublication.PublicationId,
            secondPublication.PublicationId);
        StoreCacheRow(
            secondPublication.PublicationId,
            PublicationApiCacheKeys.PopulationTiers,
            PopulationTierJson(2));

        Assert.Equal(
            2,
            precomputer.GetPopulationTiers()![
                    ("song-a", "Solo_Guitar")]
                .BaseCount);
    }

    [Fact]
    public async Task Population_tiers_are_inherited_by_no_precompute_publications()
    {
        var first = await PublishAsync("song-a");
        StoreCacheRow(
            first.PublicationId,
            PublicationApiCacheKeys.PopulationTiers,
            PopulationTierJson(17));

        var second = await PublishAsync("song-a");

        var cached =
            Db.GetCurrentCacheLookup(
                    PublicationApiCacheKeys.PopulationTiers)
                .CachedResponse;
        Assert.NotNull(cached);
        Assert.Equal(
            second.PublicationId,
            cached!.PublicationId);
        var tiers =
            CreatePrecomputer().GetPopulationTiers()!;
        Assert.Contains(
            ("song-a", "Solo_Guitar"),
            tiers);
        Assert.Equal(
            17,
            tiers[
                    ("song-a", "Solo_Guitar")]
                .BaseCount);
    }

    [Fact]
    public void Songs_response_cache_policy_treats_route_as_live()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/songs";

        Assert.False(
            PublicApiResponseCachePolicy.TryCreateRequestPlan(
                context,
                out _));
        Assert.False(
            PublicApiResponseCachePolicy.IsCacheableRequest(
                context.Request,
                out _));
    }

    private async Task<(long PublicationId, long ScrapeId)>
        PublishAsync(params string[] songIds)
    {
        var persistence = new FestivalPersistence(DataSource);
        await persistence.SaveSongsVersionedAsync(
            songIds.Select(CreateCatalogSong).ToArray());
        var scrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(scrapeId, songIds.Length, 10, 1, 100);
        Db.PublishScrapeRun(
            scrapeId,
            promoteCachedResponses: false);
        return (
            Db.GetPublicationPointerState()
                .CurrentPublicationId!.Value,
            scrapeId);
    }

    private FestivalService CreateFestivalService(
        params string[] songIds) =>
        FestivalService.CreateFromSongCatalogSnapshot(
            songIds.Select(CreateCatalogSong).ToArray());

    private PathDataStore CreateStore(
        bool usePublicationArtifacts = false) =>
        new(
            DataSource,
            null,
            Options.Create(new ScraperOptions
            {
                UsePublicationPathArtifacts =
                    usePublicationArtifacts,
            }));

    private GlobalLeaderboardPersistence
        CreateLeaderboardPersistence() =>
        new(
            Db,
            NullLoggerFactory.Instance,
            NullLogger<GlobalLeaderboardPersistence>.Instance,
            DataSource,
            Options.Create(new FeatureOptions()));

    private ScrapeTimePrecomputer CreatePrecomputer() =>
        new(
            CreateLeaderboardPersistence(),
            Db,
            CreateStore(),
            new ScrapeProgressTracker(),
            NullLogger<ScrapeTimePrecomputer>.Instance,
            NullLoggerFactory.Instance,
            new JsonSerializerOptions(
                JsonSerializerDefaults.Web),
            new FeatureOptions());

    private void StoreCacheRow(
        long publicationId,
        string cacheKey,
        byte[] json)
    {
        ExecuteNonQuery(
            """
            INSERT INTO publication_api_response_cache (
                publication_id, cache_key, json_data, etag, cached_at)
            VALUES (
                @publicationId,
                @cacheKey,
                @json,
                @etag,
                now())
            ON CONFLICT (publication_id, cache_key) DO UPDATE SET
                json_data = EXCLUDED.json_data,
                etag = EXCLUDED.etag,
                cached_at = EXCLUDED.cached_at
            """,
            command =>
            {
                command.Parameters.AddWithValue(
                    "publicationId",
                    publicationId);
                command.Parameters.AddWithValue(
                    "cacheKey",
                    cacheKey);
                command.Parameters.AddWithValue("json", json);
                command.Parameters.AddWithValue(
                    "etag",
                    ResponseCacheService.ComputeETag(json));
            });
    }

    private static byte[] PopulationTierJson(int baseCount) =>
        Encoding.UTF8.GetBytes(
            "[{\"songId\":\"song-a\","
            + "\"instrument\":\"Solo_Guitar\","
            + "\"data\":{\"bc\":"
            + baseCount.ToString(
                System.Globalization.CultureInfo
                    .InvariantCulture)
            + ",\"t\":[]}}]");

    private void ExecuteNonQuery(
        string sql,
        Action<NpgsqlCommand>? configure = null)
    {
        using var connection = DataSource.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        configure?.Invoke(command);
        command.ExecuteNonQuery();
    }

    private static Song CreateCatalogSong(string songId) =>
        new()
        {
            _title = songId,
            lastModified = new DateTime(
                2026,
                7,
                31,
                12,
                0,
                0,
                DateTimeKind.Utc),
            track = new Track
            {
                su = songId,
                tt = songId,
                an = "Artist",
                ab = "Album",
                au = $"https://example.test/{songId}.jpg",
                sig = "4/4",
                ge = ["rock"],
                ry = 2026,
                mt = 120,
                dn = 200,
                @in = new In { gr = 1 },
            },
        };
}
