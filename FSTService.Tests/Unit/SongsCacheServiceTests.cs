using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FortniteFestival.Core;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;

namespace FSTService.Tests.Unit;

public sealed class SongsCacheServiceTests
{
    [Fact]
    public void Public_max_scores_omit_missing_instrument_values()
    {
        var result = SongsCacheService.BuildPublicMaxScores(
            new SongMaxScores
            {
                MaxProLeadScore = 209_100,
                MaxProCymbalsScore = 130_000,
                MaxProDrumsScore = 125_000,
            });

        Assert.NotNull(result);
        Assert.Equal(
            new Dictionary<string, int>
            {
                ["Solo_PeripheralGuitar"] = 209_100,
                ["Solo_PeripheralCymbals"] = 130_000,
                ["Solo_PeripheralDrums"] = 125_000,
            },
            result);
    }

    [Fact]
    public void Cache_round_trips_and_invalidates_live_payload()
    {
        var cache = new SongsCacheService();
        var data = """{"songs":[]}"""u8.ToArray();

        var etag = cache.Set(data);

        var cached = cache.Get();
        Assert.NotNull(cached);
        Assert.Equal(data, cached.Value.Json);
        Assert.Equal(etag, cached.Value.ETag);

        cache.Invalidate();
        Assert.Null(cache.Get());
    }

    [Fact]
    public void Expired_cache_can_still_be_served_as_last_good_fallback()
    {
        var cache = new SongsCacheService(
            cacheTtl: TimeSpan.Zero);
        var data = "stale"u8.ToArray();
        var etag = cache.Set(data);

        Assert.Null(cache.Get());
        var stale = cache.GetStale();
        Assert.NotNull(stale);
        Assert.Equal(data, stale.Value.Json);
        Assert.Equal(etag, stale.Value.ETag);
    }

    [Fact]
    public void Publication_change_invalidates_L1()
    {
        long? publicationId = 1;
        var cache = new SongsCacheService(
            () => publicationId,
            TimeSpan.FromMinutes(5));
        cache.Set("publication-1"u8.ToArray());
        Assert.NotNull(cache.Get());

        publicationId = 2;

        Assert.Null(cache.Get());
        Assert.Null(cache.GetStale());
    }

    [Fact]
    public void Stale_builder_cannot_install_after_invalidation()
    {
        var cache = new SongsCacheService();
        var token = cache.CaptureBuildToken();
        cache.Invalidate();

        Assert.Equal(
            SongsCacheWriteResult.Stale,
            cache.TrySetIfBuildTokenUnchanged(
                "stale"u8.ToArray(),
                token,
                out _));
        Assert.Null(cache.Get());
    }

    [Fact]
    public void Content_mutation_blocks_spanning_install_and_refreshes_once()
    {
        var cache = new SongsCacheService();
        cache.Set("old"u8.ToArray());
        var refreshes = 0;
        cache.SetDurableRefresh(
            () => Interlocked.Increment(ref refreshes));
        var beforeMutation = cache.CaptureBuildToken();

        using (cache.BeginContentMutation())
        {
            Assert.Null(cache.Get());
            var duringMutation =
                cache.CaptureBuildToken();
            Assert.Equal(
                SongsCacheWriteResult.Blocked,
                cache.TrySetIfBuildTokenUnchanged(
                    "during"u8.ToArray(),
                    duringMutation,
                    out _));
        }

        Assert.Equal(1, refreshes);
        Assert.Equal(
            SongsCacheWriteResult.Stale,
            cache.TrySetIfBuildTokenUnchanged(
                "stale"u8.ToArray(),
                beforeMutation,
                out _));
    }

    [Fact]
    public void BuildSongsJson_preserves_live_path_state_and_tiers()
    {
        var json = SongsCacheService.BuildSongsJson(
            [
                CreateSong("song-b"),
                new Song
                {
                    track = new Track { su = null!, tt = "Invalid" },
                },
                CreateSong("song-a"),
            ],
            new Dictionary<string, SongMaxScores>
            {
                ["song-a"] = new()
                {
                    MaxLeadScore = 123_456,
                    DoubleBassSupported = true,
                    ArtifactGenerationId = "generation-a",
                    ExpectedInstruments = ["Solo_Guitar"],
                    CHOptVersion = "4.5.6",
                    CHOptBinarySha256 = new string('c', 64),
                    GenerationProfile = "profile-v3",
                },
            },
            currentSeason: 42,
            popTiers: new Dictionary<
                (string SongId, string Instrument),
                PopulationTierData>
            {
                [("song-a", "Solo_Guitar")] = new()
                {
                    BaseCount = 10,
                    Tiers = [new PopulationTier
                    {
                        Leeway = -5,
                        Total = 4,
                    }],
                },
            },
            new JsonSerializerOptions(
                JsonSerializerDefaults.Web));

        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            42,
            document.RootElement
                .GetProperty("currentSeason")
                .GetInt32());
        var songs = document.RootElement
            .GetProperty("songs")
            .EnumerateArray()
            .ToArray();
        Assert.Equal(2, songs.Length);
        Assert.Equal(
            "song-a",
            songs[0].GetProperty("songId").GetString());
        Assert.Equal(
            123_456,
            songs[0].GetProperty("maxScores")
                .GetProperty("Solo_Guitar")
                .GetInt32());
        Assert.Equal(
            10,
            songs[0].GetProperty("populationTiers")
                .GetProperty("Solo_Guitar")
                .GetProperty("bc")
                .GetInt32());
        Assert.Equal(
            "generation-a",
            songs[0].GetProperty("pathArtifactGenerationId")
                .GetString());
        Assert.False(
            songs[0].TryGetProperty(
                "awaitingPublication",
                out _));
        Assert.False(
            songs[0].TryGetProperty(
                "pathChoptBinarySha999",
                out _));
        Assert.Equal(
            JsonValueKind.Null,
            songs[1].GetProperty("populationTiers")
                .ValueKind);
    }

    [Fact]
    public void BuildSongsJson_omits_null_optional_properties()
    {
        var options = new JsonSerializerOptions(
            JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition =
                JsonIgnoreCondition.WhenWritingNull,
        };
        var json = SongsCacheService.BuildSongsJson(
            [CreateSong("song-a")],
            new Dictionary<string, SongMaxScores>(),
            1,
            popTiers: new Dictionary<
                (string SongId, string Instrument),
                PopulationTierData>(),
            options);

        using var document = JsonDocument.Parse(json);
        var song = document.RootElement
            .GetProperty("songs")[0];
        Assert.False(
            song.TryGetProperty("maxScores", out _));
        Assert.False(
            song.TryGetProperty(
                "pathArtifactGenerationId",
                out _));
        Assert.False(
            song.TryGetProperty("populationTiers", out _));
    }

    [Fact]
    public void OrderSongsForPublicResponse_is_stable()
    {
        var first = CreateSong("song-b");
        var second = CreateSong("song-a");

        var forward =
            SongsCacheService.OrderSongsForPublicResponse(
                    [first, second])
                .Select(song => song.track.su);
        var reverse =
            SongsCacheService.OrderSongsForPublicResponse(
                    [second, first])
                .Select(song => song.track.su);

        Assert.Equal(["song-a", "song-b"], forward);
        Assert.Equal(forward, reverse);
    }

    private static Song CreateSong(string songId) =>
        new()
        {
            track = new Track
            {
                su = songId,
                tt = songId,
                @in = new In { gr = 1 },
            },
        };
}
