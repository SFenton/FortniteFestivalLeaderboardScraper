using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;

namespace FSTService.Tests.Unit;

public sealed class LeaderboardRivalHeadToHeadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComputeHeadToHeadFromProfiles_UsesPublishedScopeOnlyWhenRequested(
        bool usePublishedReadScope)
    {
        var observedScope = false;

        LeaderboardRivalsCalculator.ComputeHeadToHeadFromProfiles(
            "user_a",
            "rival_b",
            "Solo_Guitar",
            "totalscore",
            usePublishedReadScope,
            () =>
            {
                observedScope =
                    InstrumentDatabase.IsPublishedSoloReadScopeActive;
                return new Dictionary<
                    string,
                    List<PlayerScoreDto>>(
                    StringComparer.OrdinalIgnoreCase);
            });

        Assert.Equal(usePublishedReadScope, observedScope);
        Assert.False(
            InstrumentDatabase.IsPublishedSoloReadScopeActive);
    }

    [Fact]
    public void LeaderboardRivalDetail_UsesPublishedScopeOnlyWhileCacheIsFrozen()
    {
        using var cache = new ResponseCacheService(
            TimeSpan.FromMinutes(5));

        Assert.False(
            ApiEndpoints
                .ShouldUsePublishedLeaderboardRivalReadScope(
                    cache));

        cache.Freeze();

        Assert.True(
            ApiEndpoints
                .ShouldUsePublishedLeaderboardRivalReadScope(
                    cache));
    }

    [Fact]
    public void BuildHeadToHeadResult_ComputesSharedSamplesAndGapsWithApiRankFallbackAndCaps()
    {
        var userScores = new List<PlayerScoreDto>
        {
            new() { SongId = "shared_close", Instrument = "Solo_PeripheralVocals", Score = 9500, Rank = 10, ApiRank = 10 },
            new() { SongId = "shared_api_rank", Instrument = "Solo_PeripheralVocals", Score = 9200, Rank = 0, ApiRank = 25 },
            new() { SongId = "shared_unranked", Instrument = "Solo_PeripheralVocals", Score = 5000, Rank = 0, ApiRank = 0 },
            new() { SongId = "user_only_best", Instrument = "Solo_PeripheralVocals", Score = 9900, Rank = 4, ApiRank = 4 },
            new() { SongId = "user_only_unranked", Instrument = "Solo_PeripheralVocals", Score = 4000, Rank = 0, ApiRank = 0 },
        };

        var rivalScores = new List<PlayerScoreDto>
        {
            new() { SongId = "shared_close", Instrument = "Solo_PeripheralVocals", Score = 9600, Rank = 9, ApiRank = 9 },
            new() { SongId = "shared_api_rank", Instrument = "Solo_PeripheralVocals", Score = 8900, Rank = 0, ApiRank = 40 },
            new() { SongId = "shared_unranked", Instrument = "Solo_PeripheralVocals", Score = 5100, Rank = 0, ApiRank = 0 },
            new() { SongId = "rival_only_best", Instrument = "Solo_PeripheralVocals", Score = 9800, Rank = 2, ApiRank = 2 },
            new() { SongId = "rival_only_mid", Instrument = "Solo_PeripheralVocals", Score = 9100, Rank = 15, ApiRank = 15 },
        };

        var result = LeaderboardRivalsCalculator.BuildHeadToHeadResult(
            "user_a",
            "rival_b",
            "Solo_PeripheralVocals",
            "totalscore",
            userScores,
            rivalScores);

        Assert.Equal(2, result.Samples.Count);
        Assert.Equal("shared_close", result.Samples[0].SongId);
        Assert.Equal(-1, result.Samples[0].RankDelta);
        Assert.Equal(9500, result.Samples[0].UserScore);
        Assert.Equal(9600, result.Samples[0].RivalScore);
        Assert.Equal("shared_api_rank", result.Samples[1].SongId);
        Assert.Equal(25, result.Samples[1].UserRank);
        Assert.Equal(40, result.Samples[1].RivalRank);
        Assert.Equal(15, result.Samples[1].RankDelta);

        Assert.Equal(
            ["rival_only_best", "rival_only_mid"],
            result.SongsToCompete.Select(g => g.SongId).ToArray());
        Assert.Equal(
            ["user_only_best", "user_only_unranked"],
            result.YourExclusives.Select(g => g.SongId).ToArray());
    }

    [Fact]
    public void BuildHeadToHeadResult_CapsSamplesAndGapsToConfiguredLimits()
    {
        var userScores = new List<PlayerScoreDto>();
        var rivalScores = new List<PlayerScoreDto>();

        for (var i = 1; i <= 250; i++)
        {
            userScores.Add(new PlayerScoreDto
            {
                SongId = $"shared_{i:D3}",
                Instrument = "Solo_Guitar",
                Score = 10_000 - i,
                Rank = i,
            });
            rivalScores.Add(new PlayerScoreDto
            {
                SongId = $"shared_{i:D3}",
                Instrument = "Solo_Guitar",
                Score = 9_500 - i,
                Rank = i * 2,
            });
        }

        for (var i = 1; i <= 120; i++)
        {
            userScores.Add(new PlayerScoreDto
            {
                SongId = $"user_only_{i:D3}",
                Instrument = "Solo_Guitar",
                Score = 9_000 - i,
                Rank = i,
            });
            rivalScores.Add(new PlayerScoreDto
            {
                SongId = $"rival_only_{i:D3}",
                Instrument = "Solo_Guitar",
                Score = 9_000 - i,
                Rank = i,
            });
        }

        var result = LeaderboardRivalsCalculator.BuildHeadToHeadResult(
            "user_a",
            "rival_b",
            "Solo_Guitar",
            "adjusted",
            userScores,
            rivalScores);

        Assert.Equal(200, result.Samples.Count);
        Assert.Equal("shared_001", result.Samples[0].SongId);
        Assert.Equal(1, result.Samples[0].RankDelta);
        Assert.Equal(RivalsCalculator.MaxSongGapsPerDirection, result.SongsToCompete.Count);
        Assert.Equal("rival_only_001", result.SongsToCompete[0].SongId);
        Assert.Equal(RivalsCalculator.MaxSongGapsPerDirection, result.YourExclusives.Count);
        Assert.Equal("user_only_001", result.YourExclusives[0].SongId);
    }
}
