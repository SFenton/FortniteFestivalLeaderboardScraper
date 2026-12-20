using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Tests.Helpers;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class MetaDatabaseRankingsTests : IDisposable
{
    private readonly InMemoryMetaDatabase _fixture = new();
    private MetaDatabase Db => _fixture.Db;

    public void Dispose() => _fixture.Dispose();

    private static BandLeaderboardEntry MakeBandEntry(string[] teamMembers, string instrumentCombo, int score, bool isFullCombo = false)
    {
        var sortedMembers = teamMembers.OrderBy(static member => member, StringComparer.OrdinalIgnoreCase).ToArray();
        return new BandLeaderboardEntry
        {
            TeamKey = string.Join(':', sortedMembers),
            TeamMembers = teamMembers,
            InstrumentCombo = instrumentCombo,
            Score = score,
            Accuracy = 950000,
            IsFullCombo = isFullCombo,
            Stars = 5,
            Difficulty = 3,
            Season = 1,
            Rank = 1,
            Percentile = 0.5,
            Source = "scrape",
        };
    }

    private static string[] BandSongFingerprints(IEnumerable<BandSongPerformanceDto> performances) =>
        performances
            .Select(static performance => string.Join(
                '|',
                performance.SongId,
                performance.ComboId,
                performance.Rank,
                performance.TotalEntries,
                performance.Percentile.ToString("R", CultureInfo.InvariantCulture),
                performance.Score,
                performance.Accuracy,
                performance.IsFullCombo,
                performance.Stars,
                performance.Season,
                performance.EndTime))
            .ToArray();

    private void SeedBandRankingsSource()
    {
        SeedBandRankingsSource(_fixture);
    }

    private static void SeedBandRankingsSource(InMemoryMetaDatabase fixture)
    {
        var persistence = new BandLeaderboardPersistence(fixture.DataSource, Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries("song_0", "Band_Duets",
        [
            MakeBandEntry(["p1", "p2"], "0:1", 1000, isFullCombo: true),
            MakeBandEntry(["p3", "p4"], "0:3", 900),
            MakeBandEntry(["p1", "p2"], "0:0", 1100),
        ]);
        persistence.UpsertBandEntries("song_1", "Band_Duets",
        [
            MakeBandEntry(["p1", "p2"], "0:1", 1200),
            MakeBandEntry(["p3", "p4"], "0:3", 1300, isFullCombo: true),
            MakeBandEntry(["p5", "p6"], "0:1", 800),
        ]);
    }

    // ═══════════════════════════════════════════════════════════
    // CompositeRankings
    // ═══════════════════════════════════════════════════════════

    [Fact]
    public void ReplaceCompositeRankings_StoresAndRetrieves()
    {
        var rankings = new List<CompositeRankingDto>
        {
            new()
            {
                AccountId = "p1", InstrumentsPlayed = 3, TotalSongsPlayed = 100,
                CompositeRating = 0.05, CompositeRank = 1,
                GuitarAdjustedSkill = 0.03, GuitarSkillRank = 2,
                BassAdjustedSkill = 0.04, BassSkillRank = 5,
            },
            new()
            {
                AccountId = "p2", InstrumentsPlayed = 1, TotalSongsPlayed = 50,
                CompositeRating = 0.15, CompositeRank = 2,
                DrumsAdjustedSkill = 0.15, DrumsSkillRank = 1,
            },
        };

        Db.ReplaceCompositeRankings(rankings);

        var (entries, total) = Db.GetCompositeRankings(page: 1, pageSize: 50);
        Assert.Equal(2, total);
        Assert.Equal(2, entries.Count);
        Assert.Equal("p1", entries[0].AccountId);
        Assert.Equal(0.05, entries[0].CompositeRating, 4);
        Assert.Equal(0.03, entries[0].GuitarAdjustedSkill!.Value, 2);
        Assert.Null(entries[0].DrumsAdjustedSkill);
    }

    [Fact]
    public void GetCompositeRanking_SingleAccount()
    {
        Db.ReplaceCompositeRankings([new CompositeRankingDto
        {
            AccountId = "p1", InstrumentsPlayed = 2, TotalSongsPlayed = 80,
            CompositeRating = 0.1, CompositeRank = 1,
        }]);

        var r = Db.GetCompositeRanking("p1");
        Assert.NotNull(r);
        Assert.Equal(1, r.CompositeRank);
    }

    [Fact]
    public void GetCompositeRanking_ReturnsNull_ForUnknown()
    {
        Assert.Null(Db.GetCompositeRanking("nonexistent"));
    }

    [Fact]
    public void GetCompositeRankings_Pagination()
    {
        var rankings = Enumerable.Range(0, 10).Select(i => new CompositeRankingDto
        {
            AccountId = $"p{i}", InstrumentsPlayed = 1, TotalSongsPlayed = 10,
            CompositeRating = 0.1 * i, CompositeRank = i + 1,
        }).ToList();
        Db.ReplaceCompositeRankings(rankings);

        var (page1, total) = Db.GetCompositeRankings(page: 1, pageSize: 3);
        var (page2, _) = Db.GetCompositeRankings(page: 2, pageSize: 3);

        Assert.Equal(10, total);
        Assert.Equal(3, page1.Count);
        Assert.Equal(3, page2.Count);
    }

    [Fact]
    public void ReplaceCompositeRankings_Replaces_NotAppends()
    {
        Db.ReplaceCompositeRankings([new CompositeRankingDto
        {
            AccountId = "old", InstrumentsPlayed = 1, TotalSongsPlayed = 5,
            CompositeRating = 0.5, CompositeRank = 1,
        }]);

        Db.ReplaceCompositeRankings([new CompositeRankingDto
        {
            AccountId = "new", InstrumentsPlayed = 2, TotalSongsPlayed = 10,
            CompositeRating = 0.1, CompositeRank = 1,
        }]);

        var (entries, total) = Db.GetCompositeRankings();
        Assert.Equal(1, total);
        Assert.Equal("new", entries[0].AccountId);
    }

    // ═══════════════════════════════════════════════════════════
    // CompositeRankHistory
    // ═══════════════════════════════════════════════════════════

    [Fact]
    public void SnapshotCompositeRankHistory_Creates_And_Purges()
    {
        Db.ReplaceCompositeRankings([
            new CompositeRankingDto { AccountId = "p1", InstrumentsPlayed = 1, TotalSongsPlayed = 10, CompositeRating = 0.1, CompositeRank = 1 },
            new CompositeRankingDto { AccountId = "p2", InstrumentsPlayed = 1, TotalSongsPlayed = 5, CompositeRating = 0.2, CompositeRank = 2 },
        ]);

        Db.SnapshotCompositeRankHistory(); // All accounts with data

        // Both p1 and p2 should be snapshotted (sparse change-detection, no topN filter)
    }

    [Fact]
    public void SnapshotCompositeRankHistory_IncludesAdditional()
    {
        Db.ReplaceCompositeRankings([
            new CompositeRankingDto { AccountId = "p1", InstrumentsPlayed = 1, TotalSongsPlayed = 10, CompositeRating = 0.1, CompositeRank = 1 },
            new CompositeRankingDto { AccountId = "p2", InstrumentsPlayed = 1, TotalSongsPlayed = 5, CompositeRating = 0.2, CompositeRank = 2 },
        ]);

        Db.SnapshotCompositeRankHistory();
        // All accounts are included (no topN filtering)
    }

    [Fact]
    public void CleanupCompositeRankHistoryRetention_KeepsNewestRowAtOrBeforeCutoffOncePerCutoff()
    {
        var cutoff = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-DatabaseMaintenanceOptions.DefaultRankHistoryRetentionDays);
        InsertCompositeRankHistoryRow("p1", cutoff.AddDays(-30), 6);
        InsertCompositeRankHistoryRow("p1", cutoff.AddDays(-20), 5);
        InsertCompositeRankHistoryRow("p1", cutoff.AddDays(-10), 4);
        InsertCompositeRankHistoryRow("p1", cutoff.AddDays(2), 3);
        InsertCompositeRankHistoryRow("p2", cutoff.AddDays(-30), 9);

        var firstPassDeleted = Db.CleanupCompositeRankHistoryRetention();

        Assert.Equal(2, firstPassDeleted);
        Assert.Equal([cutoff.AddDays(-10), cutoff.AddDays(2)], GetCompositeRankHistoryDates("p1"));
        Assert.Equal([cutoff.AddDays(-30)], GetCompositeRankHistoryDates("p2"));

        InsertCompositeRankHistoryRow("p2", cutoff.AddDays(-5), 8);
        var secondPassDeleted = Db.CleanupCompositeRankHistoryRetention();

        Assert.Equal(0, secondPassDeleted);
        Assert.Equal([cutoff.AddDays(-30), cutoff.AddDays(-5)], GetCompositeRankHistoryDates("p2"));
    }

    // ═══════════════════════════════════════════════════════════
    // ComboLeaderboard
    // ═══════════════════════════════════════════════════════════

    [Fact]
    public void ReplaceComboLeaderboard_StoresAndRetrieves()
    {
        var entries = new List<(string AccountId, double AdjustedRating, double WeightedRating, double FcRate, long TotalScore, double MaxScorePercent, int SongsPlayed, int FullComboCount)>
        {
            ("p1", 0.05, 0.06, 0.8, 50000, 0.95, 100, 80),
            ("p2", 0.10, 0.12, 0.6, 40000, 0.90, 80, 48),
        };
        Db.ReplaceComboLeaderboard("03", entries, 2);

        var (result, total) = Db.GetComboLeaderboard("03", "adjusted", 1, 50);
        Assert.Equal(2, total);
        Assert.Equal(2, result.Count);
        Assert.Equal("p1", result[0].AccountId);
        Assert.Equal(1, result[0].Rank);
        Assert.Equal(0.05, result[0].AdjustedRating, 4);
        Assert.Equal(50000, result[0].TotalScore);
    }

    [Fact]
    public void ReplaceComboLeaderboard_ReplacesOld()
    {
        Db.ReplaceComboLeaderboard("03",
            [("old", 0.5, 0.5, 0.5, 1000, 0.5, 10, 5)], 1);
        Db.ReplaceComboLeaderboard("03",
            [("new", 0.1, 0.1, 0.8, 2000, 0.9, 20, 16)], 1);

        var (entries, total) = Db.GetComboLeaderboard("03");
        Assert.Equal(1, total);
        Assert.Equal("new", entries[0].AccountId);
    }

    [Fact]
    public void GetComboRank_SingleAccount()
    {
        Db.ReplaceComboLeaderboard("03",
            [("p1", 0.05, 0.06, 0.8, 50000, 0.95, 100, 80), ("p2", 0.10, 0.12, 0.6, 40000, 0.90, 80, 48)], 2);

        var entry = Db.GetComboRank("03", "p2");
        Assert.NotNull(entry);
        Assert.Equal(2, entry.Rank);
        Assert.Equal("p2", entry.AccountId);
    }

    [Fact]
    public void GetComboRank_ReturnsNull_ForUnknown()
    {
        Assert.Null(Db.GetComboRank("03", "nobody"));
    }

    [Fact]
    public void GetComboTotalAccounts_ReturnsCount()
    {
        Db.ReplaceComboLeaderboard("03",
            [("p1", 0.05, 0.06, 0.8, 50000, 0.95, 100, 80)], 500_000);

        Assert.Equal(500_000, Db.GetComboTotalAccounts("03"));
    }

    [Fact]
    public void GetComboTotalAccounts_ZeroForUnknown()
    {
        Assert.Equal(0, Db.GetComboTotalAccounts("nonexistent"));
    }

    [Fact]
    public void GetComboLeaderboard_Pagination()
    {
        var entries = Enumerable.Range(0, 10)
            .Select(i => ($"p{i}", 0.01 * i, 0.01 * i, 0.5, (long)(1000 * (10 - i)), 0.5, 100 - i, 50 - i))
            .ToList();
        Db.ReplaceComboLeaderboard("03", entries, 10);

        var (page1, total) = Db.GetComboLeaderboard("03", "adjusted", 1, 3);
        var (page2, _) = Db.GetComboLeaderboard("03", "adjusted", 2, 3);

        Assert.Equal(10, total);
        Assert.Equal(3, page1.Count);
        Assert.Equal(3, page2.Count);
        Assert.NotEqual(page1[0].AccountId, page2[0].AccountId);
    }

    [Fact]
    public void GetComboLeaderboard_EmptyForUnknownCombo()
    {
        var (entries, total) = Db.GetComboLeaderboard("nonexistent");
        Assert.Empty(entries);
        Assert.Equal(0, total);
    }

    [Fact]
    public void GetComboLeaderboard_FcRate_TiebreaksByTotalScoreDesc()
    {
        Db.ReplaceComboLeaderboard("03",
            [
                ("lowScoreManySongs", 0.5, 0.5, 0.75, 1_000L, 0.5, 200, 150),
                ("highScoreFewerSongs", 0.5, 0.5, 0.75, 5_000L, 0.5, 100, 75),
            ], 2);

        var (entries, total) = Db.GetComboLeaderboard("03", "fcrate", 1, 50);
        var lowScoreRank = Db.GetComboRank("03", "lowScoreManySongs", "fcrate");

        Assert.Equal(2, total);
        Assert.Equal("highScoreFewerSongs", entries[0].AccountId);
        Assert.Equal(1, entries[0].Rank);
        Assert.NotNull(lowScoreRank);
        Assert.Equal(2, lowScoreRank.Rank);
    }

    // ═══════════════════════════════════════════════════════════
    // BandTeamRankings
    // ═══════════════════════════════════════════════════════════

    [Fact]
    public void BandRankingTableSwaps_AnalyzeRankingAndStatsBeforeExposure()
    {
        SeedBandRankingsSource();
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries(
            "song_0",
            "Band_Duets",
            Enumerable.Range(0, 1024)
                .Select(index => MakeBandEntry(
                    [$"account-{index:D4}-a", $"account-{index:D4}-b"],
                    "0:1",
                    2_000 + index))
                .ToArray());
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);

        AssertAnalyzedBandTables(
            BandRankingStorageNames.GetCurrentRankingTable("Band_Duets"),
            BandRankingStorageNames.GetCurrentStatsTable("Band_Duets"));

        Db.PublishCurrentBandTeamRankings();
        AssertAnalyzedBandTables(
            BandRankingStorageNames.GetPublishedRankingTable("Band_Duets"),
            BandRankingStorageNames.GetPublishedStatsTable("Band_Duets"));

        var scrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(scrapeId, songsScraped: 2, totalEntries: 6, totalRequests: 1, totalBytes: 100);
        var preparation = Db.PrepareScrapePublication(scrapeId, promoteCachedResponses: false);
        AssertAnalyzedBandTables(
            BandRankingStorageNames.GetPreparedPublishedRankingTable(preparation.PublicationId, "Band_Duets"),
            BandRankingStorageNames.GetPreparedPublishedStatsTable(preparation.PublicationId, "Band_Duets"));

        Db.CommitPreparedScrapePublication(preparation);
        AssertAnalyzedBandTables(
            BandRankingStorageNames.GetPublishedRankingTable("Band_Duets"),
            BandRankingStorageNames.GetPublishedStatsTable("Band_Duets"));
    }

    private void AssertAnalyzedBandTables(string rankingTable, string statsTable)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using (var stats = conn.CreateCommand())
        {
            stats.CommandText = """
                SELECT EXISTS (
                    SELECT 1 FROM pg_stats
                    WHERE schemaname = 'public' AND tablename = @rankingTable AND attname = 'team_key'
                ), EXISTS (
                    SELECT 1 FROM pg_stats
                    WHERE schemaname = 'public' AND tablename = @statsTable AND attname = 'total_teams'
                )
                """;
            stats.Parameters.AddWithValue("rankingTable", rankingTable);
            stats.Parameters.AddWithValue("statsTable", statsTable);
            using var reader = stats.ExecuteReader();
            Assert.True(reader.Read());
            Assert.True(reader.GetBoolean(0), $"Missing ranking statistics for {rankingTable}");
            Assert.True(reader.GetBoolean(1), $"Missing stats-table statistics for {statsTable}");
        }

        using var explain = conn.CreateCommand();
        explain.CommandText = $"""
            EXPLAIN (FORMAT JSON, COSTS OFF)
            SELECT team_key FROM {BandRankingStorageNames.QuoteIdentifier(rankingTable)}
            WHERE band_type = 'Band_Duets'
              AND ranking_scope = 'overall'
              AND combo_id = ''
              AND team_key = 'p1:p2'
            """;
        var plan = Assert.IsType<string>(explain.ExecuteScalar());
        Assert.Contains("\"Index Name\"", plan);
        Assert.True(plan.Contains("_pkey", StringComparison.Ordinal) || plan.Contains("_ix_team", StringComparison.Ordinal), plan);
        Assert.DoesNotContain("_ix_totalscore", plan, StringComparison.Ordinal);
    }

    [Fact]
    public void RebuildBandTeamRankings_StoresOverallAndComboScopes()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        SeedBandSearchProjection("Band_Duets", "p1:p2", ["p1", "p2"], """
            {"p1":["Solo_Guitar","Solo_Bass"],"p2":["Solo_Drums"]}
            """);

        var (overall, totalTeams) = Db.GetBandTeamRankings("Band_Duets");
        Assert.Equal(3, totalTeams);
        Assert.Equal(3, overall.Count);
        Assert.Equal("p1:p2", overall[0].TeamKey);
        Assert.Equal(1, overall[0].AdjustedSkillRank);
        Assert.Collection(overall[0].Members,
            member =>
            {
                Assert.Equal("p1", member.AccountId);
                Assert.Equal(["Solo_Guitar", "Solo_Bass"], member.Instruments);
            },
            member =>
            {
                Assert.Equal("p2", member.AccountId);
                Assert.Equal(["Solo_Drums"], member.Instruments);
            });

        var comboId = BandComboIds.FromInstruments(["Solo_Guitar", "Solo_Bass"]);
        var (comboEntries, comboTotal) = Db.GetBandTeamRankings("Band_Duets", comboId);
        Assert.Equal(2, comboTotal);
        Assert.Equal(2, comboEntries.Count);
        Assert.Equal("p1:p2", comboEntries[0].TeamKey);

        var team = Db.GetBandTeamRanking("Band_Duets", "p1:p2");
        Assert.NotNull(team);
        Assert.Equal(3, team.TotalRankedTeams);
        Assert.Equal(["Solo_Guitar", "Solo_Bass"], team.Members[0].Instruments);

        var bestForP1 = Db.GetBandTeamRankingForAccount("Band_Duets", "p1", rankBy: "totalscore");
        var expectedBestForP1 = Db.GetBandTeamRankings("Band_Duets", rankBy: "totalscore")
            .Entries
            .First(entry => entry.TeamMembers.Contains("p1"));
        Assert.NotNull(bestForP1);
        Assert.Equal(expectedBestForP1.TeamKey, bestForP1.TeamKey);
        Assert.Equal(expectedBestForP1.TotalScoreRank, bestForP1.TotalScoreRank);
        Assert.Null(Db.GetBandTeamRankingForAccount("Band_Duets", "missing", rankBy: "totalscore"));

        var bestComboForP1 = Db.GetBandTeamRankingForAccount("Band_Duets", "p1", comboId, rankBy: "totalscore");
        var expectedComboBestForP1 = Db.GetBandTeamRankings("Band_Duets", comboId, rankBy: "totalscore")
            .Entries
            .First(entry => entry.TeamMembers.Contains("p1"));
        Assert.NotNull(bestComboForP1);
        Assert.Equal(expectedComboBestForP1.TeamKey, bestComboForP1.TeamKey);
        Assert.Equal(expectedComboBestForP1.TotalScoreRank, bestComboForP1.TotalScoreRank);
        Assert.Null(Db.GetBandTeamRankingForAccount("Band_Duets", "p3", comboId, rankBy: "totalscore"));

        var combos = Db.GetBandRankingCombos("Band_Duets");
        Assert.Contains(combos, entry => entry.ComboId == comboId && entry.TeamCount == 2);
        Assert.Contains(combos, entry => entry.ComboId == BandComboIds.FromInstruments(["Solo_Guitar", "Solo_Guitar"]) && entry.TeamCount == 1);
    }

    [Fact]
    public async Task RebuildBandTeamRankings_DoesNotHoldTheSchemaLockAfterFirstEnsure()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);

        // Another session holds the schema advisory lock; a rebuild that still took
        // it per transaction would block until this session released it.
        await using var holder = await _fixture.DataSource.OpenConnectionAsync();
        await using (var lockCmd = holder.CreateCommand())
        {
            lockCmd.CommandText = "SELECT pg_advisory_lock(hashtextextended('fst.band_rank_history_schema', 0))";
            await lockCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var rebuild = Task.Run(() => Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2));
            var finished = await Task.WhenAny(rebuild, Task.Delay(TimeSpan.FromSeconds(60)));
            Assert.Same(rebuild, finished);
            await rebuild;
        }
        finally
        {
            await using var unlockCmd = holder.CreateCommand();
            unlockCmd.CommandText = "SELECT pg_advisory_unlock_all()";
            await unlockCmd.ExecuteNonQueryAsync();
        }

        var (_, totalTeams) = Db.GetBandTeamRankings("Band_Duets");
        Assert.Equal(3, totalTeams);
    }

    [Fact]
    public void RebuildBandTeamRankings_DoesNotLeakOldBackupTables()
    {
        // Regression test: SwapBandCurrentTables previously checked backup
        // table existence before the batched RENAMEs executed, so the DROP
        // for the just-created backup was never queued. This caused one
        // `band_team_rankings_current_band_*_old_<suffix>` pair to leak per
        // rebuild, accumulating tens of GB of orphaned tables in production.
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);

        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT tablename
            FROM pg_tables
            WHERE schemaname = 'public'
              AND (tablename LIKE 'band_team_rankings_current_band_duets_old_%'
                   OR tablename LIKE 'band_team_ranking_stats_current_band_duets_old_%')
            ORDER BY tablename;";
        var orphans = new List<string>();
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                orphans.Add(reader.GetString(0));
        }

        Assert.Empty(orphans);
    }

    [Fact]
    public void RebuildBandTeamRankings_AllWriteModesMatch()
    {
        using var monolithicFixture = new InMemoryMetaDatabase();
        using var comboBatchedFixture = new InMemoryMetaDatabase();
        using var phasedFixture = new InMemoryMetaDatabase();

        SeedBandRankingsSource(monolithicFixture);
        SeedBandRankingsSource(comboBatchedFixture);
        SeedBandRankingsSource(phasedFixture);

        var monolithicMetrics = monolithicFixture.Db.RebuildBandTeamRankingsMeasured(
            "Band_Duets",
            totalChartedSongs: 2,
            options: new BandTeamRankingRebuildOptions
            {
                WriteMode = BandTeamRankingWriteMode.Monolithic,
                AnalyzeStagingTable = false,
            });

        var comboBatchedMetrics = comboBatchedFixture.Db.RebuildBandTeamRankingsMeasured(
            "Band_Duets",
            totalChartedSongs: 2,
            options: new BandTeamRankingRebuildOptions
            {
                WriteMode = BandTeamRankingWriteMode.ComboBatched,
                AnalyzeStagingTable = false,
            });

        var phasedMetrics = phasedFixture.Db.RebuildBandTeamRankingsMeasured(
            "Band_Duets",
            totalChartedSongs: 2,
            options: new BandTeamRankingRebuildOptions
            {
                WriteMode = BandTeamRankingWriteMode.Phased,
                AnalyzeStagingTable = false,
            });

        Assert.Equal(monolithicMetrics.ResultRowCount, comboBatchedMetrics.ResultRowCount);
        Assert.Equal(monolithicMetrics.StatsRowCount, comboBatchedMetrics.StatsRowCount);
        Assert.Equal(monolithicMetrics.DistinctComboCount, comboBatchedMetrics.DistinctComboCount);
        Assert.Equal(monolithicMetrics.ResultRowCount, phasedMetrics.ResultRowCount);
        Assert.Equal(monolithicMetrics.StatsRowCount, phasedMetrics.StatsRowCount);
        Assert.Equal(monolithicMetrics.DistinctComboCount, phasedMetrics.DistinctComboCount);

        var monolithicOverall = monolithicFixture.Db.GetBandTeamRankings("Band_Duets", pageSize: 50).Entries
            .Select(SerializeBandTeamRanking)
            .ToList();
        var comboBatchedOverall = comboBatchedFixture.Db.GetBandTeamRankings("Band_Duets", pageSize: 50).Entries
            .Select(SerializeBandTeamRanking)
            .ToList();
        var phasedOverall = phasedFixture.Db.GetBandTeamRankings("Band_Duets", pageSize: 50).Entries
            .Select(SerializeBandTeamRanking)
            .ToList();
        Assert.Equal(monolithicOverall, comboBatchedOverall);
        Assert.Equal(monolithicOverall, phasedOverall);

        var monolithicCombos = monolithicFixture.Db.GetBandRankingCombos("Band_Duets")
            .OrderBy(entry => entry.ComboId, StringComparer.OrdinalIgnoreCase)
            .Select(entry => $"{entry.ComboId}:{entry.TeamCount}")
            .ToList();
        var comboBatchedCombos = comboBatchedFixture.Db.GetBandRankingCombos("Band_Duets")
            .OrderBy(entry => entry.ComboId, StringComparer.OrdinalIgnoreCase)
            .Select(entry => $"{entry.ComboId}:{entry.TeamCount}")
            .ToList();
        var phasedCombos = phasedFixture.Db.GetBandRankingCombos("Band_Duets")
            .OrderBy(entry => entry.ComboId, StringComparer.OrdinalIgnoreCase)
            .Select(entry => $"{entry.ComboId}:{entry.TeamCount}")
            .ToList();
        Assert.Equal(monolithicCombos, comboBatchedCombos);
        Assert.Equal(monolithicCombos, phasedCombos);

        foreach (var comboId in monolithicFixture.Db.GetBandRankingCombos("Band_Duets").Select(entry => entry.ComboId))
        {
            var monolithicEntries = monolithicFixture.Db.GetBandTeamRankings("Band_Duets", comboId, pageSize: 50).Entries
                .Select(SerializeBandTeamRanking)
                .ToList();
            var comboBatchedEntries = comboBatchedFixture.Db.GetBandTeamRankings("Band_Duets", comboId, pageSize: 50).Entries
                .Select(SerializeBandTeamRanking)
                .ToList();
            var phasedEntries = phasedFixture.Db.GetBandTeamRankings("Band_Duets", comboId, pageSize: 50).Entries
                .Select(SerializeBandTeamRanking)
                .ToList();
            Assert.Equal(monolithicEntries, comboBatchedEntries);
            Assert.Equal(monolithicEntries, phasedEntries);
        }
    }

    [Fact]
    public void BandRankHistoryV2Schema_EnsuresTablesAndCurrentMetadataColumnsIdempotently()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        _ = Db.GetBandRankHistoryV2Parity("Band_Duets", today);
        _ = Db.GetBandRankHistoryV2Parity("Band_Duets", today);

        Assert.True(TableExists("band_team_ranking_generation"));
        Assert.True(TableExists("band_team_rank_history_snapshot_v2"));
        Assert.True(TableExists("band_team_rank_history_points_v2"));
        Assert.True(TableExists("band_team_rank_history_latest_v2"));
        Assert.True(ColumnExists("band_rank_history_jobs", "source_generation"));
        Assert.True(ColumnExists("band_rank_history_job_chunks", "chunk_ordinal"));
        Assert.True(ColumnExists("band_rank_history_job_chunks", "team_key_start"));
        Assert.True(ColumnExists("band_rank_history_job_chunks", "team_key_end"));
        Assert.True(ColumnExists("band_rank_history_job_chunks", "estimated_rows"));
        Assert.True(ColumnExists("band_rank_history_job_chunks", "source_generation"));
        Assert.True(ColumnExists("band_team_rankings_current_band_duets", "ranking_generation"));
        Assert.True(ColumnExists("band_team_rankings_current_band_duets", "row_fingerprint"));
    }

    [Fact]
    public async Task BandRankHistoryV2Schema_ConcurrentEnsuresAreSerialized()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var tasks = Enumerable.Range(0, 8)
            .Select(index => Task.Run(() =>
                Db.GetBandRankHistoryV2Parity(
                    index % 2 == 0 ? "Band_Duets" : "Band_Trios",
                    today)))
            .ToArray();

        await Task.WhenAll(tasks);

        Assert.True(ColumnExists("band_rank_history_jobs", "source_generation"));
        Assert.True(ColumnExists("band_rank_history_job_chunks", "source_generation"));
    }

    [Fact]
    public async Task BandTeamRankingRebuilds_ConcurrentSchemaSetupAreSerialized()
    {
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries("song_0", "Band_Duets",
        [
            MakeBandEntry(["p1", "p2"], "0:1", 1000),
            MakeBandEntry(["p3", "p4"], "0:3", 900),
        ]);
        persistence.UpsertBandEntries("song_0", "Band_Trios",
        [
            MakeBandEntry(["p1", "p2", "p3"], "0:1:3", 1200),
            MakeBandEntry(["p4", "p5", "p6"], "0:2:3", 1100),
        ]);

        for (var wave = 0; wave < 3; wave++)
        {
            await Task.WhenAll(
                Task.Run(() => Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 1)),
                Task.Run(() => Db.RebuildBandTeamRankings("Band_Trios", totalChartedSongs: 1)));
        }

        Assert.Equal(2, Db.GetBandTeamRankings("Band_Duets").TotalTeams);
        Assert.Equal(2, Db.GetBandTeamRankings("Band_Trios").TotalTeams);
    }

    [Fact]
    public void BandRankHistoryV2Schema_DoesNotRecreateRetiredLatestSnapshotLookupIndexes()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _ = Db.GetBandRankHistoryV2Parity("Band_Duets", today);

        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                to_regclass('public.ix_btrhlv2_snapshot') IS NULL,
                to_regclass('public.band_team_rank_history_latest_v2_duet_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_latest_v2_trio_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_latest_v2_quad_snapshot_id_band_type_idx') IS NULL
            """;

        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.True(reader.GetBoolean(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.GetBoolean(2));
        Assert.True(reader.GetBoolean(3));
    }

    [Fact]
    public void RetiredBandRankHistoryLatestSnapshotLookupIndexMaintenanceSqlIsValid()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _ = Db.GetBandRankHistoryV2Parity("Band_Duets", today);

        using var conn = _fixture.DataSource.OpenConnection();
        foreach (var statement in new[]
        {
            """
            CREATE INDEX CONCURRENTLY band_team_rank_history_latest_v2_duet_snapshot_id_band_type_idx
                ON public.band_team_rank_history_latest_v2_duets USING btree (snapshot_id, band_type)
            """,
            """
            CREATE INDEX CONCURRENTLY band_team_rank_history_latest_v2_trio_snapshot_id_band_type_idx
                ON public.band_team_rank_history_latest_v2_trios USING btree (snapshot_id, band_type)
            """,
            """
            CREATE INDEX CONCURRENTLY band_team_rank_history_latest_v2_quad_snapshot_id_band_type_idx
                ON public.band_team_rank_history_latest_v2_quad USING btree (snapshot_id, band_type)
            """,
            """
            CREATE INDEX ix_btrhlv2_snapshot
                ON ONLY public.band_team_rank_history_latest_v2 USING btree (snapshot_id, band_type)
            """,
            """
            ALTER INDEX public.ix_btrhlv2_snapshot
                ATTACH PARTITION public.band_team_rank_history_latest_v2_duet_snapshot_id_band_type_idx
            """,
            """
            ALTER INDEX public.ix_btrhlv2_snapshot
                ATTACH PARTITION public.band_team_rank_history_latest_v2_trio_snapshot_id_band_type_idx
            """,
            """
            ALTER INDEX public.ix_btrhlv2_snapshot
                ATTACH PARTITION public.band_team_rank_history_latest_v2_quad_snapshot_id_band_type_idx
            """,
        })
        {
            using var maintenance = conn.CreateCommand();
            maintenance.CommandText = statement;
            maintenance.ExecuteNonQuery();
        }

        using (var verify = conn.CreateCommand())
        {
            verify.CommandText = """
                SELECT COUNT(*)
                FROM pg_index
                WHERE indexrelid IN (
                    'public.ix_btrhlv2_snapshot'::regclass,
                    'public.band_team_rank_history_latest_v2_duet_snapshot_id_band_type_idx'::regclass,
                    'public.band_team_rank_history_latest_v2_trio_snapshot_id_band_type_idx'::regclass,
                    'public.band_team_rank_history_latest_v2_quad_snapshot_id_band_type_idx'::regclass)
                  AND indisvalid
                  AND indisready
                """;

            Assert.Equal(4L, (long)verify.ExecuteScalar()!);
        }

        using (var drop = conn.CreateCommand())
        {
            drop.CommandText = "DROP INDEX public.ix_btrhlv2_snapshot";
            drop.ExecuteNonQuery();
        }

        using var removed = conn.CreateCommand();
        removed.CommandText = """
            SELECT
                to_regclass('public.ix_btrhlv2_snapshot') IS NULL,
                to_regclass('public.band_team_rank_history_latest_v2_duet_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_latest_v2_trio_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_latest_v2_quad_snapshot_id_band_type_idx') IS NULL
            """;

        using var removedReader = removed.ExecuteReader();
        Assert.True(removedReader.Read());
        Assert.True(removedReader.GetBoolean(0));
        Assert.True(removedReader.GetBoolean(1));
        Assert.True(removedReader.GetBoolean(2));
        Assert.True(removedReader.GetBoolean(3));
    }

    [Fact]
    public void BandRankHistoryV2Schema_DoesNotRecreateRetiredPointsSnapshotLookupIndexes()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _ = Db.GetBandRankHistoryV2Parity("Band_Duets", today);

        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                to_regclass('public.ix_btrhpv2_snapshot') IS NULL,
                to_regclass('public.band_team_rank_history_points_v2_duet_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_points_v2_trio_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_points_v2_quad_snapshot_id_band_type_idx') IS NULL
            """;

        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.True(reader.GetBoolean(0));
        Assert.True(reader.GetBoolean(1));
        Assert.True(reader.GetBoolean(2));
        Assert.True(reader.GetBoolean(3));
    }

    [Fact]
    public void RetiredBandRankHistoryPointsSnapshotLookupIndexMaintenanceSqlIsValid()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        _ = Db.GetBandRankHistoryV2Parity("Band_Duets", today);

        using var conn = _fixture.DataSource.OpenConnection();
        foreach (var statement in new[]
        {
            """
            CREATE INDEX CONCURRENTLY band_team_rank_history_points_v2_duet_snapshot_id_band_type_idx
                ON public.band_team_rank_history_points_v2_duets USING btree (snapshot_id, band_type)
            """,
            """
            CREATE INDEX CONCURRENTLY band_team_rank_history_points_v2_trio_snapshot_id_band_type_idx
                ON public.band_team_rank_history_points_v2_trios USING btree (snapshot_id, band_type)
            """,
            """
            CREATE INDEX CONCURRENTLY band_team_rank_history_points_v2_quad_snapshot_id_band_type_idx
                ON public.band_team_rank_history_points_v2_quad USING btree (snapshot_id, band_type)
            """,
            """
            CREATE INDEX ix_btrhpv2_snapshot
                ON ONLY public.band_team_rank_history_points_v2 USING btree (snapshot_id, band_type)
            """,
            """
            ALTER INDEX public.ix_btrhpv2_snapshot
                ATTACH PARTITION public.band_team_rank_history_points_v2_duet_snapshot_id_band_type_idx
            """,
            """
            ALTER INDEX public.ix_btrhpv2_snapshot
                ATTACH PARTITION public.band_team_rank_history_points_v2_trio_snapshot_id_band_type_idx
            """,
            """
            ALTER INDEX public.ix_btrhpv2_snapshot
                ATTACH PARTITION public.band_team_rank_history_points_v2_quad_snapshot_id_band_type_idx
            """,
        })
        {
            using var maintenance = conn.CreateCommand();
            maintenance.CommandText = statement;
            maintenance.ExecuteNonQuery();
        }

        using (var verify = conn.CreateCommand())
        {
            verify.CommandText = """
                SELECT COUNT(*)
                FROM pg_index
                WHERE indexrelid IN (
                    'public.ix_btrhpv2_snapshot'::regclass,
                    'public.band_team_rank_history_points_v2_duet_snapshot_id_band_type_idx'::regclass,
                    'public.band_team_rank_history_points_v2_trio_snapshot_id_band_type_idx'::regclass,
                    'public.band_team_rank_history_points_v2_quad_snapshot_id_band_type_idx'::regclass)
                  AND indisvalid
                  AND indisready
                """;

            Assert.Equal(4L, (long)verify.ExecuteScalar()!);
        }

        using (var drop = conn.CreateCommand())
        {
            drop.CommandText = "DROP INDEX public.ix_btrhpv2_snapshot";
            drop.ExecuteNonQuery();
        }

        using var removed = conn.CreateCommand();
        removed.CommandText = """
            SELECT
                to_regclass('public.ix_btrhpv2_snapshot') IS NULL,
                to_regclass('public.band_team_rank_history_points_v2_duet_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_points_v2_trio_snapshot_id_band_type_idx') IS NULL,
                to_regclass('public.band_team_rank_history_points_v2_quad_snapshot_id_band_type_idx') IS NULL
            """;

        using var removedReader = removed.ExecuteReader();
        Assert.True(removedReader.Read());
        Assert.True(removedReader.GetBoolean(0));
        Assert.True(removedReader.GetBoolean(1));
        Assert.True(removedReader.GetBoolean(2));
        Assert.True(removedReader.GetBoolean(3));
    }

    [Fact]
    public void RebuildBandTeamRankings_PopulatesGenerationAndRowFingerprints()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);

        var metadata = GetCurrentBandRankingMetadata("Band_Duets");

        Assert.True(metadata.RowCount > 0);
        Assert.Equal(metadata.RowCount, metadata.RowsWithGeneration);
        Assert.Equal(metadata.RowCount, metadata.RowsWithFingerprint);
        Assert.Equal(1, metadata.DistinctGenerationCount);
        Assert.True(metadata.GenerationId > 0);
        Assert.Equal("published", GetBandRankingGenerationStatus(metadata.GenerationId));
        Assert.Equal(metadata.RowCount, GetBandRankingGenerationRowCount(metadata.GenerationId));
    }

    [Fact]
    public void SnapshotBandRankHistory_SameDayRerun_DoesNotDuplicateRows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        var initialRankingRows = CountBandHistoryRows("band_team_rank_history", "Band_Duets");
        var initialStatsRows = CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets");

        Db.SnapshotBandRankHistory("Band_Duets");

        Assert.Equal(initialRankingRows, CountBandHistoryRows("band_team_rank_history", "Band_Duets"));
        Assert.Equal(initialStatsRows, CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets"));
    }

    [Fact]
    public void SnapshotBandRankHistory_ChangedRerun_AddsNewSnapshotRows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        BackdateBandHistory("Band_Duets", yesterday);
        var baselineRows = CountBandHistoryRows("band_team_rank_history", "Band_Duets");

        var persistence = new BandLeaderboardPersistence(_fixture.DataSource, Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries("song_1", "Band_Duets",
        [
            MakeBandEntry(["p1", "p2"], "0:1", 1500),
            MakeBandEntry(["p3", "p4"], "0:3", 1300, isFullCombo: true),
            MakeBandEntry(["p5", "p6"], "0:1", 800),
        ]);

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Assert.True(CountBandHistoryRows("band_team_rank_history", "Band_Duets") > baselineRows);
        Assert.True(CountBandHistoryRows("band_team_rank_history", "Band_Duets", today) > 0);
    }

    [Fact]
    public void SnapshotBandRankHistory_LegacyModeDoesNotWriteV2Rows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        Assert.True(CountBandHistoryRows("band_team_rank_history_points", "Band_Duets") > 0);
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets"));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_latest_v2", "Band_Duets"));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_snapshot_v2", "Band_Duets"));
    }

    [Fact]
    public void RebuildBandTeamRankings_WithoutRowFingerprints_HistoryComputesSameFingerprints()
    {
        SeedBandRankingsSource();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var computedDuringRebuild = ReadCurrentRankingFingerprints("Band_Duets");

        Db.RebuildBandTeamRankings(
            "Band_Duets",
            totalChartedSongs: 2,
            options: new BandTeamRankingRebuildOptions { ComputeRowFingerprints = false });
        var metadata = GetCurrentBandRankingMetadata("Band_Duets");
        Assert.True(metadata.RowCount > 0);
        Assert.Equal(0, metadata.RowsWithFingerprint);
        Db.SnapshotBandRankHistoryChunked(
            "Band_Duets",
            new BandRankHistorySnapshotOptions { WriteMode = BandRankHistoryWriteMode.Dual });
        var computedDuringSnapshot = ReadV2LatestFingerprints("Band_Duets", today);

        Assert.NotEmpty(computedDuringRebuild);
        Assert.Equal(computedDuringRebuild, computedDuringSnapshot);
    }

    private SortedDictionary<string, string> ReadCurrentRankingFingerprints(string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT ranking_scope || '|' || combo_id || '|' || team_key, row_fingerprint
            FROM {BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentRankingTable(bandType))}
            WHERE band_type = @bandType;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        var fingerprints = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            fingerprints[reader.GetString(0)] = reader.GetString(1);
        return fingerprints;
    }

    private SortedDictionary<string, string> ReadV2LatestFingerprints(string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT ranking_scope || '|' || combo_id || '|' || team_key, row_fingerprint
            FROM band_team_rank_history_latest_v2
            WHERE band_type = @bandType
              AND snapshot_date = @snapshotDate;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        var fingerprints = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            fingerprints[reader.GetString(0)] = reader.GetString(1);
        return fingerprints;
    }

    [Fact]
    public void SnapshotBandRankHistory_DualModeWritesV2ParityAndApiStillUsesLegacyHistory()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var result = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var legacyRows = CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", today);
        var v2Rows = CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today);
        var latestRows = CountBandHistoryRows("band_team_rank_history_latest_v2", "Band_Duets", today);
        var parity = Db.GetBandRankHistoryV2Parity("Band_Duets", today);

        Assert.True(result.RowsInserted > 0);
        Assert.True(legacyRows > 0);
        Assert.Equal(legacyRows, v2Rows);
        Assert.Equal(legacyRows, latestRows);
        Assert.Equal(legacyRows, parity.LegacyRows);
        Assert.Equal(legacyRows, parity.V2Rows);
        Assert.Equal(legacyRows, parity.MatchingRows);
        Assert.Equal(0, parity.MissingFromV2);
        Assert.Equal(0, parity.MissingFromLegacy);
        Assert.Equal(0, parity.ValueMismatches);
        Assert.True(parity.CompleteSnapshots > 0);
        Assert.Equal(0, parity.IncompleteSnapshots);
        Assert.Equal(parity.LegacyStatsRows, parity.V2SnapshotSourceRows);
        Assert.Equal(latestRows, CountV2LatestRowsWithGenerationAndFingerprint("Band_Duets", today));

        var latestParity = Db.GetBandRankHistoryV2LatestParity("Band_Duets", today);
        Assert.Equal(legacyRows, latestParity.V2PointRows);
        Assert.Equal(legacyRows, latestParity.LatestRowsForSnapshot);
        Assert.Equal(legacyRows, latestParity.MatchingLatestRows);
        Assert.Equal(0, latestParity.MissingFromLatest);
        Assert.Equal(0, latestParity.LatestMismatches);
        Assert.Equal(0, latestParity.ExtraLatestRowsForSnapshot);

        DeleteV2BandHistory("Band_Duets");
        Assert.NotEmpty(Db.GetBandRankHistory("Band_Duets", "p1:p2"));
    }

    [Fact]
    public void SnapshotBandRankHistory_DualModeSameDayRerunDoesNotDuplicateV2Points()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var initialV2Rows = CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today);

        var rerun = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        Assert.Equal(0, rerun.RowsInserted);
        Assert.Equal(initialV2Rows, CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today));
        Assert.Equal(CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", today), CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today));
    }

    [Fact]
    public void SnapshotBandRankHistory_V2OnlyModeWritesOnlyV2History()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var result = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var v2Rows = CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today);

        Assert.True(result.RowsInserted > 0);
        Assert.True(v2Rows > 0);
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history", "Band_Duets", today));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", today));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_latest", "Band_Duets", today));
        Assert.Equal(0, CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets", today));
        Assert.Equal(v2Rows, CountBandHistoryRows("band_team_rank_history_latest_v2", "Band_Duets", today));
        Assert.True(CountBandHistoryRows("band_team_rank_history_snapshot_v2", "Band_Duets", today) > 0);

        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        Assert.NotEmpty(v2Db.GetBandRankHistory("Band_Duets", "p1:p2"));
    }

    [Fact]
    public void SnapshotBandRankHistory_V2OnlyModeUsesV2LatestForSameDayRerun()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var initialV2Rows = CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today);

        var rerun = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });

        Assert.Equal(0, rerun.RowsInserted);
        Assert.Equal(initialV2Rows, CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", today));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history", "Band_Duets", today));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", today));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_latest", "Band_Duets", today));
    }

    [Fact]
    public void GetBandRankHistoryV2Parity_ReportsValueMismatchSamples()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        ChangeOneV2BandHistoryRank("Band_Duets", today);

        var parity = Db.GetBandRankHistoryV2Parity("Band_Duets", today, sampleLimit: 1);
        var sample = Assert.Single(parity.Samples);

        Assert.Equal(0, parity.MissingFromV2);
        Assert.Equal(0, parity.MissingFromLegacy);
        Assert.Equal(1, parity.ValueMismatches);
        Assert.Equal("value_mismatch", sample.MismatchKind);
        Assert.Contains("adjusted_skill_rank", sample.MismatchedColumns);
    }

    [Fact]
    public void GetBandRankHistoryV2LatestParity_ReportsStaleLatestRow()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        StaleOneV2LatestRow("Band_Duets", today);

        var parity = Db.GetBandRankHistoryV2LatestParity("Band_Duets", today, sampleLimit: 1);
        var sample = Assert.Single(parity.Samples);

        Assert.Equal(1, parity.LatestMismatches);
        Assert.Equal("latest_mismatch", sample.MismatchKind);
        Assert.Contains("snapshot_date", sample.MismatchedColumns);
    }

    [Fact]
    public void SnapshotBandRankHistory_DualModeDoesNotRegressV2LatestRows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var future = today.AddDays(1);
        SetV2LatestSnapshotDate("Band_Duets", "p1:p2", future);
        UpdateBandEntryScore("song_1", "Band_Duets", "p1:p2", 1600);

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var latestDates = GetV2LatestSnapshotDates("Band_Duets", "p1:p2");
        Assert.NotEmpty(latestDates);
        Assert.All(latestDates, date => Assert.Equal(future, date));
    }

    [Fact]
    public void BackfillBandRankHistoryV2FromLegacy_CopiesOldLegacySnapshotAndDoesNotRegressLatest()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var legacyOnlyDate = today.AddDays(-1);
        CloneBandHistorySnapshot("Band_Duets", today, legacyOnlyDate);
        var legacyRows = CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", legacyOnlyDate);

        var dryRun = Db.BackfillBandRankHistoryV2FromLegacy("Band_Duets", new BandRankHistoryV2BackfillOptions
        {
            StartDate = legacyOnlyDate,
            EndDate = legacyOnlyDate,
        });

        Assert.True(legacyRows > 0);
        Assert.True(dryRun.SlicesTotal > 0);
        Assert.Equal(legacyRows, dryRun.MissingV2Rows);
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", legacyOnlyDate));

        var firstRun = Db.BackfillBandRankHistoryV2FromLegacy("Band_Duets", new BandRankHistoryV2BackfillOptions
        {
            StartDate = legacyOnlyDate,
            EndDate = legacyOnlyDate,
            Execute = true,
        });
        var parity = Db.GetBandRankHistoryV2Parity("Band_Duets", legacyOnlyDate);
        var latestDates = GetV2LatestSnapshotDates("Band_Duets", "p1:p2");

        Assert.Equal(legacyRows, firstRun.PointRowsInserted);
        Assert.Equal(legacyRows, CountBandHistoryRows("band_team_rank_history_points_v2", "Band_Duets", legacyOnlyDate));
        Assert.Equal(legacyRows, parity.LegacyRows);
        Assert.Equal(legacyRows, parity.V2Rows);
        Assert.Equal(legacyRows, parity.MatchingRows);
        Assert.Equal(0, parity.MissingFromV2);
        Assert.Equal(0, parity.MissingFromLegacy);
        Assert.Equal(0, parity.ValueMismatches);
        Assert.All(latestDates, date => Assert.Equal(today, date));

        var secondRun = Db.BackfillBandRankHistoryV2FromLegacy("Band_Duets", new BandRankHistoryV2BackfillOptions
        {
            StartDate = legacyOnlyDate,
            EndDate = legacyOnlyDate,
            Execute = true,
        });

        Assert.Equal(0, secondRun.SlicesTotal);
        Assert.Equal(0, secondRun.PointRowsInserted);
    }

    [Fact]
    public void GetBandRankHistoryV2ReadPreview_ReportsCurrentFallbackTruncation()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var legacyOnlyDate = today.AddDays(-1);
        CloneBandHistorySnapshot("Band_Duets", today, legacyOnlyDate);

        using var fallbackDb = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowWithLegacyFallback);
        var fallbackHistory = fallbackDb.GetBandRankHistory("Band_Duets", "p1:p2");
        var preview = Db.GetBandRankHistoryV2ReadPreview("Band_Duets", "p1:p2", days: 30);

        Assert.DoesNotContain(legacyOnlyDate.ToString("yyyy-MM-dd"), fallbackHistory.Select(static row => row.SnapshotDate));
        Assert.True(preview.CurrentV2FallbackWouldHideLegacyDates);
        Assert.Contains(legacyOnlyDate.ToString("yyyy-MM-dd"), preview.LegacyDatesHiddenByCurrentV2Fallback);
        Assert.Contains(legacyOnlyDate.ToString("yyyy-MM-dd"), preview.MergedDates);
    }

    [Fact]
    public void GetBandRankHistoryWideNarrowParity_CleanSnapshotHasNoMismatches()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var wideRows = CountBandHistoryRows("band_team_rank_history", "Band_Duets", today);
        var parity = Db.GetBandRankHistoryWideNarrowParity("Band_Duets", today);

        Assert.True(wideRows > 0);
        Assert.Equal(wideRows, parity.WideRows);
        Assert.Equal(wideRows, parity.NarrowRows);
        Assert.Equal(wideRows, parity.MatchingRows);
        Assert.Equal(0, parity.MissingFromNarrow);
        Assert.Equal(0, parity.MissingFromWide);
        Assert.Equal(0, parity.ValueMismatches);
        Assert.Empty(parity.Samples);
    }

    [Fact]
    public void GetBandRankHistoryWideNarrowParity_ReportsMissingNarrowRows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        DeleteOneBandHistoryRow("band_team_rank_history_points", "Band_Duets", today);

        var parity = Db.GetBandRankHistoryWideNarrowParity("Band_Duets", today);
        var sample = Assert.Single(parity.Samples);

        Assert.Equal(1, parity.MissingFromNarrow);
        Assert.Equal(0, parity.MissingFromWide);
        Assert.Equal(0, parity.ValueMismatches);
        Assert.Equal("missing_from_narrow", sample.MismatchKind);
    }

    [Fact]
    public void GetBandRankHistoryWideNarrowParity_ReportsMissingWideRows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        DeleteOneBandHistoryRow("band_team_rank_history", "Band_Duets", today);

        var parity = Db.GetBandRankHistoryWideNarrowParity("Band_Duets", today);
        var sample = Assert.Single(parity.Samples);

        Assert.Equal(0, parity.MissingFromNarrow);
        Assert.Equal(1, parity.MissingFromWide);
        Assert.Equal(0, parity.ValueMismatches);
        Assert.Equal("missing_from_wide", sample.MismatchKind);
    }

    [Fact]
    public void GetBandRankHistoryWideNarrowParity_ReportsValueMismatchSamples()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        ChangeOneNarrowBandHistoryRank("Band_Duets", today);

        var parity = Db.GetBandRankHistoryWideNarrowParity("Band_Duets", today, sampleLimit: 1);
        var sample = Assert.Single(parity.Samples);

        Assert.Equal(0, parity.MissingFromNarrow);
        Assert.Equal(0, parity.MissingFromWide);
        Assert.Equal(1, parity.ValueMismatches);
        Assert.Equal("value_mismatch", sample.MismatchKind);
        Assert.Contains("adjusted_skill_rank", sample.MismatchedColumns);
    }

    [Fact]
    public void GetBandRankHistory_V2NarrowOnlyReadsV2WhenLegacyRowsAreGone()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.Dual,
        });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var legacyHistory = Db.GetBandRankHistory("Band_Duets", "p1:p2");
        Assert.NotEmpty(legacyHistory);
        DeleteLegacyBandHistory("Band_Duets");

        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        var v2History = v2Db.GetBandRankHistory("Band_Duets", "p1:p2");
        var status = v2Db.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal(legacyHistory.Select(static row => row.SnapshotDate), v2History.Select(static row => row.SnapshotDate));
        Assert.Equal(legacyHistory.Select(static row => row.AdjustedSkillRank), v2History.Select(static row => row.AdjustedSkillRank));
        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(today.ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
    }

    [Fact]
    public void GetBandRankHistory_CompactV3DuetsReadsReadyProjectionWhenV2RowsAreGone()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });

        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        var expectedOverall = v2Db.GetBandRankHistory("Band_Duets", "p1:p2");
        var comboId = BandComboIds.FromEpicRawCombo("0:1");
        var expectedCombo = v2Db.GetBandRankHistory("Band_Duets", "p1:p2", comboId);
        SeedCompactV3Duets();

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM band_team_rank_history_points_v2 WHERE band_type = 'Band_Duets'";
            cmd.ExecuteNonQuery();
        }

        using var compactDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.V2NarrowOnly,
            compactV3DuetsReadEnabled: true);
        var actualOverall = compactDb.GetBandRankHistory("Band_Duets", "p1:p2");
        var actualCombo = compactDb.GetBandRankHistory("Band_Duets", "p1:p2", comboId);

        Assert.Equal(JsonSerializer.Serialize(expectedOverall), JsonSerializer.Serialize(actualOverall));
        Assert.Equal(JsonSerializer.Serialize(expectedCombo), JsonSerializer.Serialize(actualCombo));
    }

    [Fact]
    public void GetBandRankHistoryStatus_CompactV3UsesReadyStateWhenV2MetadataIsGone()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });
        SeedCompactV3Duets();

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                DELETE FROM band_team_rank_history_points_v2 WHERE band_type = 'Band_Duets';
                DELETE FROM band_team_rank_history_snapshot_v2 WHERE band_type = 'Band_Duets';
                """;
            cmd.ExecuteNonQuery();
        }

        using var compactDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.V2NarrowOnly,
            compactV3DuetsReadEnabled: true);

        var status = compactDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
    }

    [Fact]
    public void GetBandRankHistory_CompactV3TriosReadsReadyProjectionWhenV2RowsAreGone()
    {
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries("song_0", "Band_Trios",
        [
            MakeBandEntry(["p1", "p2", "p3"], "0:1:3", 1000, isFullCombo: true),
            MakeBandEntry(["p4", "p5", "p6"], "0:1:3", 900),
        ]);
        persistence.UpsertBandEntries("song_1", "Band_Trios",
        [
            MakeBandEntry(["p1", "p2", "p3"], "0:1:3", 1200),
            MakeBandEntry(["p4", "p5", "p6"], "0:1:3", 1100, isFullCombo: true),
        ]);

        Db.RebuildBandTeamRankings("Band_Trios", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Trios", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });

        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        var expectedOverall = v2Db.GetBandRankHistory("Band_Trios", "p1:p2:p3");
        var comboId = BandComboIds.FromEpicRawCombo("0:1:3");
        var expectedCombo = v2Db.GetBandRankHistory("Band_Trios", "p1:p2:p3", comboId);
        SeedCompactV3Trios();

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM band_team_rank_history_points_v2 WHERE band_type = 'Band_Trios'";
            cmd.ExecuteNonQuery();
        }

        using var compactDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.V2NarrowOnly,
            compactV3TriosReadEnabled: true);
        var actualOverall = compactDb.GetBandRankHistory("Band_Trios", "p1:p2:p3");
        var actualCombo = compactDb.GetBandRankHistory("Band_Trios", "p1:p2:p3", comboId);

        Assert.Equal(JsonSerializer.Serialize(expectedOverall), JsonSerializer.Serialize(actualOverall));
        Assert.Equal(JsonSerializer.Serialize(expectedCombo), JsonSerializer.Serialize(actualCombo));
    }

    [Fact]
    public void GetBandRankHistory_CompactV3QuadReadsReadyProjectionWhenV2RowsAreGone()
    {
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries("song_0", "Band_Quad",
        [
            MakeBandEntry(["p1", "p2", "p3", "p4"], "0:1:2:3", 1000, isFullCombo: true),
            MakeBandEntry(["p5", "p6", "p7", "p8"], "0:1:2:3", 900),
        ]);
        persistence.UpsertBandEntries("song_1", "Band_Quad",
        [
            MakeBandEntry(["p1", "p2", "p3", "p4"], "0:1:2:3", 1200),
            MakeBandEntry(["p5", "p6", "p7", "p8"], "0:1:2:3", 1100, isFullCombo: true),
        ]);

        Db.RebuildBandTeamRankings("Band_Quad", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Quad", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });

        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        var expectedOverall = v2Db.GetBandRankHistory("Band_Quad", "p1:p2:p3:p4");
        var comboId = BandComboIds.FromEpicRawCombo("0:1:2:3");
        var expectedCombo = v2Db.GetBandRankHistory("Band_Quad", "p1:p2:p3:p4", comboId);
        SeedCompactV3Quad();

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM band_team_rank_history_points_v2 WHERE band_type = 'Band_Quad'";
            cmd.ExecuteNonQuery();
        }

        using var compactDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.V2NarrowOnly,
            compactV3QuadReadEnabled: true);
        var actualOverall = compactDb.GetBandRankHistory("Band_Quad", "p1:p2:p3:p4");
        var actualCombo = compactDb.GetBandRankHistory("Band_Quad", "p1:p2:p3:p4", comboId);

        Assert.Equal(JsonSerializer.Serialize(expectedOverall), JsonSerializer.Serialize(actualOverall));
        Assert.Equal(JsonSerializer.Serialize(expectedCombo), JsonSerializer.Serialize(actualCombo));
    }

    [Fact]
    public void GetBandRankHistory_V2NarrowOnlyDoesNotFallbackToLegacy()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        var history = v2Db.GetBandRankHistory("Band_Duets", "p1:p2");
        var status = v2Db.GetBandRankHistoryStatus("Band_Duets");

        Assert.Empty(history);
        Assert.Equal("stale", status.HistoryStatus);
        Assert.Null(status.HistoryComputedThrough);
    }

    [Fact]
    public void GetBandRankHistory_V2NarrowWithLegacyFallbackUsesLegacyWhenV2Missing()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        using var fallbackDb = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowWithLegacyFallback);
        var history = fallbackDb.GetBandRankHistory("Band_Duets", "p1:p2");
        var status = fallbackDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.NotEmpty(history);
        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
    }

    [Fact]
    public void GetBandRankHistory_WideReadSourceDoesNotUseNarrowOnlyRows()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            UseWideHistoryCompatibilityWrite = false,
            UseNarrowHistory = true,
        });

        using var wideDb = CreateMetaDatabase(BandRankHistoryApiReadSource.Wide);
        using var narrowDb = CreateMetaDatabase(BandRankHistoryApiReadSource.Narrow);

        Assert.Empty(wideDb.GetBandRankHistory("Band_Duets", "p1:p2"));
        Assert.NotEmpty(narrowDb.GetBandRankHistory("Band_Duets", "p1:p2"));
    }

    [Fact]
    public void GetBandRankHistory_NarrowWithWideFallbackReportsFreshNarrowThroughWhenWideIsStale()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var staleWideDate = today.AddDays(-1);
        CloneBandHistorySnapshot("Band_Duets", today, staleWideDate);
        DeleteBandHistorySnapshotRows("band_team_rank_history", "Band_Duets", today);
        DeleteBandHistorySnapshotRows("band_team_ranking_stats_history", "Band_Duets", today);

        using var fallbackDb = CreateMetaDatabase(BandRankHistoryApiReadSource.NarrowWithWideFallback);
        var history = fallbackDb.GetBandRankHistory("Band_Duets", "p1:p2");
        var status = fallbackDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.Contains(today.ToString("yyyy-MM-dd"), history.Select(static row => row.SnapshotDate));
        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(today.ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
    }

    [Fact]
    public void SnapshotBandRankHistory_WritesLatestStateAndNarrowPoints()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var result = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        Assert.True(result.RowsScanned > 0);
        Assert.True(result.RowsInserted > 0);
        Assert.True(CountBandHistoryRows("band_team_rank_history", "Band_Duets") > 0);
        Assert.True(CountBandHistoryRows("band_team_rank_history_points", "Band_Duets") > 0);
        Assert.True(CountBandHistoryRows("band_team_rank_history_latest", "Band_Duets") > 0);
    }

    [Fact]
    public void SnapshotBandRankHistory_NarrowOnlyStillServesApiHistory()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            UseWideHistoryCompatibilityWrite = false,
            UseNarrowHistory = true,
            UseLatestState = true,
        });

        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history", "Band_Duets"));
        Assert.True(CountBandHistoryRows("band_team_rank_history_points", "Band_Duets") > 0);
        Assert.NotEmpty(Db.GetBandRankHistory("Band_Duets", "p1:p2"));
        var status = Db.GetBandRankHistoryStatus("Band_Duets");
        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
    }

    [Fact]
    public void GetBandRankHistoryStatus_UsesStatsHistoryWhenPointsAreAbsent()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM band_team_rank_history_points WHERE band_type = @bandType";
            cmd.Parameters.AddWithValue("bandType", "Band_Duets");
            cmd.ExecuteNonQuery();
        }

        var status = Db.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
    }

    [Fact]
    public void GetBandRankHistoryStatus_DisabledModeReportsDisabledAndRetainsStaleTimestamps()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
        });
        SeedCompactV3Duets();

        var currentComputedAt = new DateTime(2026, 8, 3, 9, 0, 51, DateTimeKind.Utc);
        var historyDate = new DateOnly(2026, 7, 5);
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                UPDATE {BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentStatsTable("Band_Duets"))}
                SET computed_at = @currentComputedAt
                WHERE band_type = 'Band_Duets';

                UPDATE band_team_rank_history_points_v3_duets
                SET snapshot_date = @historyDate;

                UPDATE band_rank_history_compact_v3_state
                SET max_snapshot_date = @historyDate
                WHERE band_type = 'Band_Duets';

                DELETE FROM band_team_rank_history_points_v2 WHERE band_type = 'Band_Duets';
                DELETE FROM band_team_rank_history_snapshot_v2 WHERE band_type = 'Band_Duets';
                """;
            cmd.Parameters.AddWithValue("currentComputedAt", currentComputedAt);
            cmd.Parameters.AddWithValue("historyDate", historyDate);
            cmd.ExecuteNonQuery();
        }

        var job = Db.EnqueueBandRankHistoryJob(
            9001,
            "Band_Duets",
            historyDate,
            BandRankHistoryMode.Background.ToString(),
            coalesceSameDay: false);
        Db.CompleteBandRankHistoryJob(job.JobId, new BandRankHistorySnapshotResult());

        using var disabledDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.V2NarrowOnly,
            compactV3DuetsReadEnabled: true,
            mode: BandRankHistoryMode.Disabled);

        var status = disabledDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal("disabled", status.HistoryStatus);
        Assert.StartsWith("2026-08-03T09:00:51", status.CurrentRankingsComputedAt);
        Assert.Equal("2026-07-05", status.HistoryComputedThrough);
        Assert.NotNull(status.HistoryJobUpdatedAt);
        Assert.Contains("writes are disabled", status.HistoryMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2026-07-05", status.HistoryMessage, StringComparison.Ordinal);
        Assert.Contains("2026-08-03", status.HistoryMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void GetBandRankHistoryStatus_EnabledModeReportsStaleWhenHistoryPredatesCurrentRankingDate()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        SetBandHistoryFreshnessDates(
            "Band_Duets",
            new DateTime(2026, 8, 3, 9, 0, 51, DateTimeKind.Utc),
            new DateOnly(2026, 7, 5));

        using var enabledDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.Wide,
            mode: BandRankHistoryMode.Inline);

        var status = enabledDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal("stale", status.HistoryStatus);
        Assert.Equal("2026-07-05", status.HistoryComputedThrough);
        Assert.Contains("current rankings are dated 2026-08-03 UTC", status.HistoryMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void GetBandRankHistoryStatus_EnabledModeReportsCurrentOnlyWhenDatesAlign()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        var alignedDate = new DateOnly(2026, 8, 3);
        SetBandHistoryFreshnessDates(
            "Band_Duets",
            new DateTime(2026, 8, 3, 23, 59, 59, DateTimeKind.Utc),
            alignedDate);

        using var enabledDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.Wide,
            mode: BandRankHistoryMode.Inline);

        var status = enabledDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal("2026-08-03", status.HistoryComputedThrough);
        Assert.Null(status.HistoryMessage);
    }

    [Theory]
    [InlineData("queued", "catching_up", "queued for background catch-up")]
    [InlineData("running", "catching_up", "catching up")]
    [InlineData("paused", "catching_up", "paused while current scrape work has priority")]
    [InlineData("failed", "failed", "test history failure")]
    public void GetBandRankHistoryStatus_PreservesBackgroundJobStatus(
        string jobState,
        string expectedStatus,
        string expectedMessage)
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        var job = Db.EnqueueBandRankHistoryJob(
            9002,
            "Band_Duets",
            DateOnly.FromDateTime(DateTime.UtcNow),
            BandRankHistoryMode.Background.ToString(),
            coalesceSameDay: false);

        if (jobState != "queued")
            Assert.True(Db.TryStartBandRankHistoryJob(job.JobId));

        switch (jobState)
        {
            case "paused":
                Db.PauseBandRankHistoryJob(job.JobId, "test pause");
                break;
            case "failed":
                Db.FailBandRankHistoryJob(job.JobId, "test history failure");
                break;
        }

        using var backgroundDb = CreateMetaDatabase(
            BandRankHistoryApiReadSource.Wide,
            mode: BandRankHistoryMode.Background);

        var status = backgroundDb.GetBandRankHistoryStatus("Band_Duets");

        Assert.Equal(expectedStatus, status.HistoryStatus);
        Assert.NotNull(status.HistoryJobUpdatedAt);
        Assert.Contains(expectedMessage, status.HistoryMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CleanupBandRankHistoryRetention_DeletesOnlyConfiguredBatchPerHistoryTable()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions());
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var cutoff = today.AddDays(-365);
        var oldSnapshot = cutoff.AddDays(-20);
        var retainedCutoffSnapshot = cutoff.AddDays(-10);
        CloneBandHistorySnapshot("Band_Duets", today, oldSnapshot);
        CloneBandHistorySnapshot("Band_Duets", today, retainedCutoffSnapshot);
        var initialOldWideRows = CountBandHistoryRows("band_team_rank_history", "Band_Duets", oldSnapshot);
        var initialOldPointRows = CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", oldSnapshot);
        var initialOldStatsRows = CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets", oldSnapshot);

        var firstPassDeleted = Db.CleanupBandRankHistoryRetention("Band_Duets", batchSize: 1, maxBatches: 1);

        Assert.Equal(3, firstPassDeleted);
        Assert.Equal(initialOldWideRows - 1, CountBandHistoryRows("band_team_rank_history", "Band_Duets", oldSnapshot));
        Assert.Equal(initialOldPointRows - 1, CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", oldSnapshot));
        Assert.Equal(initialOldStatsRows - 1, CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets", oldSnapshot));

        Db.CleanupBandRankHistoryRetention("Band_Duets", batchSize: 100, maxBatches: 10);

        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history", "Band_Duets", oldSnapshot));
        Assert.Equal(0, CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", oldSnapshot));
        Assert.Equal(0, CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets", oldSnapshot));
        Assert.True(CountBandHistoryRows("band_team_rank_history", "Band_Duets", retainedCutoffSnapshot) > 0);
        Assert.True(CountBandHistoryRows("band_team_rank_history_points", "Band_Duets", retainedCutoffSnapshot) > 0);
        Assert.True(CountBandHistoryRows("band_team_ranking_stats_history", "Band_Duets", retainedCutoffSnapshot) > 0);
    }

    [Fact]
    public void EnqueueBandRankHistoryJob_CoalescesOlderSameDayJobs()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var oldJob = Db.EnqueueBandRankHistoryJob(100, "Band_Duets", today, "Background", coalesceSameDay: true);
        var newJob = Db.EnqueueBandRankHistoryJob(101, "Band_Duets", today, "Background", coalesceSameDay: true);

        Assert.NotEqual(oldJob.JobId, newJob.JobId);
        Assert.Equal("superseded", GetBandHistoryJobStatus(oldJob.JobId));
        Assert.Equal(newJob.JobId, Db.GetNextBandRankHistoryJob()?.JobId);
    }

    [Fact]
    public void GetNextBandRankHistoryJob_requires_current_published_scrape_and_supersedes_failed_candidates()
    {
        var publishedScrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(publishedScrapeId, 1, 10, 1, 100);
        Db.PublishScrapeRun(publishedScrapeId, promoteCachedResponses: false);

        var candidateScrapeId = Db.StartScrapeRun();
        var candidateJob = Db.EnqueueBandRankHistoryJob(
            candidateScrapeId,
            "Band_Duets",
            DateOnly.FromDateTime(DateTime.UtcNow),
            "Background",
            coalesceSameDay: false);

        Assert.Null(Db.GetNextBandRankHistoryJob(
            requirePublishedScrape: true));

        Db.FailScrapeRun(candidateScrapeId, "post_process", "injected");

        Assert.Null(Db.GetNextBandRankHistoryJob(
            requirePublishedScrape: true));
        Assert.Equal("superseded", GetBandHistoryJobStatus(candidateJob.JobId));
    }

    [Fact]
    public void GetNextBandRankHistoryJob_accepts_job_for_current_published_scrape()
    {
        var publishedScrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(publishedScrapeId, 1, 10, 1, 100);
        Db.PublishScrapeRun(publishedScrapeId, promoteCachedResponses: false);
        var publishedJob = Db.EnqueueBandRankHistoryJob(
            publishedScrapeId,
            "Band_Duets",
            DateOnly.FromDateTime(DateTime.UtcNow),
            "Background",
            coalesceSameDay: false);

        Assert.Equal(
            publishedJob.JobId,
            Db.GetNextBandRankHistoryJob(
                requirePublishedScrape: true)?.JobId);
    }

    [Fact]
    public void FailedBandRankHistoryJob_BecomesNextJobOnlyWithinRetryPolicy()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var job = Db.EnqueueBandRankHistoryJob(200, "Band_Duets", today, "Background", coalesceSameDay: true);

        Assert.True(Db.TryStartBandRankHistoryJob(job.JobId, maxAttempts: 2));
        Db.FailBandRankHistoryJob(job.JobId, "stream timeout");

        Assert.Null(Db.GetNextBandRankHistoryJob(maxAttempts: 2, retryDelay: TimeSpan.FromHours(1)));

        var retry = Db.GetNextBandRankHistoryJob(maxAttempts: 2, retryDelay: TimeSpan.Zero);
        Assert.NotNull(retry);
        Assert.Equal(job.JobId, retry.JobId);

        Assert.True(Db.TryStartBandRankHistoryJob(job.JobId, maxAttempts: 2));
        Db.FailBandRankHistoryJob(job.JobId, "second timeout");

        Assert.Null(Db.GetNextBandRankHistoryJob(maxAttempts: 2, retryDelay: TimeSpan.Zero));
    }

    [Fact]
    public void TryStartBandRankHistoryJob_RestartsFailedJobAndClearsFailureFields()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var job = Db.EnqueueBandRankHistoryJob(201, "Band_Duets", today, "Background", coalesceSameDay: true);

        Assert.True(Db.TryStartBandRankHistoryJob(job.JobId, maxAttempts: 3));
        Db.FailBandRankHistoryJob(job.JobId, "temporary failure");

        Assert.True(Db.TryStartBandRankHistoryJob(job.JobId, maxAttempts: 3));
        var status = GetBandHistoryJobStatusDetails(job.JobId);

        Assert.Equal("running", status.Status);
        Assert.Equal(2, status.Attempts);
        Assert.Null(status.LastError);
        Assert.Null(status.FailedAt);
    }

    [Fact]
    public void SnapshotBandRankHistoryChunked_ResumesFailedChunkWithoutDuplicatingCompletedChunks()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var job = Db.EnqueueBandRankHistoryJob(202, "Band_Duets", today, "Background", coalesceSameDay: true);

        var first = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions(), job.JobId);
        Db.CompleteBandRankHistoryJob(job.JobId, first);
        var initialRows = CountBandHistoryRows("band_team_rank_history", "Band_Duets", today);
        var initialCompleteChunks = CountBandHistoryChunks(job.JobId, "complete");

        Assert.True(first.ChunksTotal > 1);
        Assert.Equal(first.ChunksTotal, initialCompleteChunks);

        FailOneBandHistoryChunk(job.JobId);
        var failedCounts = GetBandHistoryChunkStatusCounts(job.JobId);
        Assert.Equal(first.ChunksTotal - 1, failedCounts.Complete);
        Assert.Equal(1, failedCounts.Failed);

        var retry = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions(), job.JobId);
        Db.CompleteBandRankHistoryJob(job.JobId, retry);

        Assert.Equal(first.ChunksTotal, retry.ChunksTotal);
        Assert.Equal(first.ChunksTotal, retry.ChunksCompleted);
        Assert.Equal(first.ChunksTotal, CountBandHistoryChunks(job.JobId, "complete"));
        Assert.Equal(0, CountBandHistoryChunks(job.JobId, "failed"));
        Assert.Equal(initialRows, CountBandHistoryRows("band_team_rank_history", "Band_Duets", today));
        Assert.Equal("complete", GetBandHistoryJobStatus(job.JobId));
    }

    [Fact]
    public void SnapshotBandRankHistoryChunked_RangeSplitsLargeJobChunksAndRecordsGeneration()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var metadata = GetCurrentBandRankingMetadata("Band_Duets");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var job = Db.EnqueueBandRankHistoryJob(203, "Band_Duets", today, "Background", coalesceSameDay: true);

        var result = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            ChunkSize = 1,
            CleanupRetention = false,
        }, job.JobId);
        Db.CompleteBandRankHistoryJob(job.JobId, result);

        var chunks = GetBandHistoryChunkRanges(job.JobId);
        var coverage = GetBandHistoryChunkCoverage(job.JobId, "Band_Duets");

        Assert.True(chunks.Count > 1);
        Assert.Equal(chunks.Count, result.ChunksTotal);
        Assert.Equal(chunks.Count, result.ChunksCompleted);
        Assert.Equal(metadata.RowCount, chunks.Sum(static chunk => chunk.EstimatedRows));
        Assert.Equal(metadata.RowCount, result.RowsScanned);
        Assert.Equal(metadata.RowCount, coverage.CoveredRows);
        Assert.Equal(0, coverage.RowsWithWrongMatchCount);
        Assert.All(chunks, static chunk => Assert.Equal("complete", chunk.Status));
        Assert.All(chunks.Where(static chunk => chunk.EstimatedRows > 0), chunk =>
        {
            Assert.NotNull(chunk.TeamKeyStart);
            Assert.NotNull(chunk.TeamKeyEnd);
            Assert.True(chunk.SourceGeneration > 0);
            Assert.Equal(metadata.GenerationId, chunk.SourceGeneration);
        });
    }

    [Fact]
    public void SnapshotBandRankHistoryChunked_PreservesExistingLegacyJobChunks()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var job = Db.EnqueueBandRankHistoryJob(204, "Band_Duets", today, "Background", coalesceSameDay: true);
        InsertLegacyStyleBandHistoryChunks(job.JobId, "Band_Duets");

        var result = Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            ChunkSize = 1,
            CleanupRetention = false,
        }, job.JobId);
        Db.CompleteBandRankHistoryJob(job.JobId, result);

        var chunks = GetBandHistoryChunkRanges(job.JobId);

        Assert.True(chunks.Count > 1);
        Assert.Equal(chunks.Count, result.ChunksTotal);
        Assert.All(chunks, static chunk => Assert.Equal(0, chunk.ChunkOrdinal));
        Assert.All(chunks, static chunk => Assert.Null(chunk.TeamKeyStart));
        Assert.All(chunks, static chunk => Assert.Null(chunk.TeamKeyEnd));
        Assert.All(chunks, static chunk => Assert.Equal("complete", chunk.Status));
    }

    [Fact]
    public void GetBandRankHistory_ReturnsSnapshotsForTeam()
    {
        SeedBandRankingsSource();

        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistory("Band_Duets");

        var current = Db.GetBandTeamRanking("Band_Duets", "p1:p2");
        var history = Db.GetBandRankHistory("Band_Duets", "p1:p2");

        Assert.NotNull(current);
        var snapshot = Assert.Single(history);
        Assert.Equal(current.AdjustedSkillRank, snapshot.AdjustedSkillRank);
        Assert.Equal(current.WeightedRank, snapshot.WeightedRank);
        Assert.Equal(current.FcRateRank, snapshot.FcRateRank);
        Assert.Equal(current.TotalScoreRank, snapshot.TotalScoreRank);
        Assert.Equal(current.TotalChartedSongs, snapshot.TotalChartedSongs);
        Assert.Equal(current.TotalRankedTeams, snapshot.TotalRankedTeams);
    }
    [Fact]
    public void GetPublishedBandSongPerformances_ReadsPublishedDuplicateComboProjection()
    {
        const string songId = "5ec7617e-f48d-4353-9830-b8a1f22be9bb";
        const string teamKey = "195e93ef108143b2975ee46662d4d0e1:4c2a1300df4c49a9b9d2b352d704bdf0:db9342c9dd874c799b58f177ec899f5e";
        const string comboId = "Solo_Bass+Solo_Bass+Solo_Drums";

        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries(songId, "Band_Trios",
        [
            MakeBandEntry([
                "195e93ef108143b2975ee46662d4d0e1",
                "db9342c9dd874c799b58f177ec899f5e",
                "4c2a1300df4c49a9b9d2b352d704bdf0",
            ], "1:1:3", 519611),
            MakeBandEntry(["other1", "other2", "other3"], "1:1:3", 600000),
        ]);
        RebuildCurrentBandProjectionScope(songId, "Band_Trios", "combo", comboId);
        DeleteBandEntries("Band_Trios");

        var published = Db.GetPublishedBandSongPerformances(
            "Band_Trios",
            teamKey,
            comboId);
        var performance = Assert.Single(published.Entries);

        Assert.True(published.IsAvailable);
        Assert.Equal(songId, performance.SongId);
        Assert.Equal(comboId, performance.ComboId);
        Assert.Equal(2, performance.Rank);
        Assert.Equal(2, performance.TotalEntries);
        Assert.Equal(100.0, performance.Percentile, 3);
        Assert.Equal(519611, performance.Score);
    }

    [Fact]
    public void GetBandSongPerformanceExtremes_ReturnsLimitedBestAndWorst()
    {
        SeedBandRankingsSource();

        var extremes = Db.GetBandSongPerformanceExtremes(
            "Band_Duets",
            "p1:p2",
            limit: 1,
            readMode: BandSongPerformanceReadMode.CurrentState);
        var (best, worst) = extremes;

        Assert.True(extremes.IsAvailable);
        var bestSong = Assert.Single(best);
        var worstSong = Assert.Single(worst);
        Assert.Equal("song_0", bestSong.SongId);
        Assert.Equal(50.0, bestSong.Percentile, 3);
        Assert.Equal(1, bestSong.Season);
        Assert.Equal("song_1", worstSong.SongId);
        Assert.Equal(66.667, worstSong.Percentile, 3);
        Assert.Equal(1, worstSong.Season);
    }

    [Fact]
    public void GetBandSongPerformanceExtremes_UsesPublishedCurrentProjectionWhenLiveRowsMutate()
    {
        SeedBandRankingsSource();
        RebuildCurrentBandProjectionScope("song_0", "Band_Duets", "overall", string.Empty);
        RebuildCurrentBandProjectionScope("song_1", "Band_Duets", "overall", string.Empty);

        var baseline = Db.GetBandSongPerformanceExtremes("Band_Duets", "p1:p2", limit: 1);
        var baselineRows = Db.GetPublishedBandSongPerformances("Band_Duets", "p1:p2");

        UpdateBandEntryScore("song_0", "Band_Duets", "p1:p2", 1);
        UpdateBandEntryScore("song_1", "Band_Duets", "p1:p2", 999_999);

        var actual = Db.GetBandSongPerformanceExtremes("Band_Duets", "p1:p2", limit: 1);
        var actualRows = Db.GetPublishedBandSongPerformances("Band_Duets", "p1:p2");

        Assert.True(baseline.IsAvailable);
        Assert.True(baselineRows.IsAvailable);
        Assert.True(actual.IsAvailable);
        Assert.True(actualRows.IsAvailable);
        Assert.Equal(BandSongFingerprints(baseline.Best), BandSongFingerprints(actual.Best));
        Assert.Equal(BandSongFingerprints(baseline.Worst), BandSongFingerprints(actual.Worst));
        Assert.Equal(BandSongFingerprints(baselineRows.Entries), BandSongFingerprints(actualRows.Entries));
        Assert.Equal(BandSongFingerprints([actualRows.Entries[0]]), BandSongFingerprints(actual.Best));
        Assert.Equal(BandSongFingerprints([actualRows.Entries[^1]]), BandSongFingerprints(actual.Worst));
        Assert.DoesNotContain(actual.Best.Concat(actual.Worst), performance => performance.Score == 999_999);
    }

    [Theory]
    [InlineData(null, "overall", "")]
    [InlineData("Solo_Guitar+Solo_Bass", "combo", "Solo_Guitar+Solo_Bass")]
    public void GetBandSongPerformanceExtremes_IgnoresUnpublishedCandidateGeneration(
        string? comboId,
        string rankingScope,
        string scopeComboId)
    {
        SeedBandRankingsSource();
        RebuildCurrentBandProjectionScope("song_0", "Band_Duets", rankingScope, scopeComboId);
        RebuildCurrentBandProjectionScope("song_1", "Band_Duets", rankingScope, scopeComboId);
        var baseline = Db.GetBandSongPerformanceExtremes("Band_Duets", "p1:p2", comboId, limit: 1);

        UpdateBandEntryScore("song_0", "Band_Duets", "p1:p2", 1);
        UpdateBandEntryScore("song_1", "Band_Duets", "p1:p2", 999_999);
        RebuildCurrentBandProjectionScope("song_0", "Band_Duets", rankingScope, scopeComboId, publishOnSuccess: false);
        RebuildCurrentBandProjectionScope("song_1", "Band_Duets", rankingScope, scopeComboId, publishOnSuccess: false);

        var actual = Db.GetBandSongPerformanceExtremes("Band_Duets", "p1:p2", comboId, limit: 1);

        Assert.True(baseline.IsAvailable);
        Assert.True(actual.IsAvailable);
        Assert.Equal(BandSongFingerprints(baseline.Best), BandSongFingerprints(actual.Best));
        Assert.Equal(BandSongFingerprints(baseline.Worst), BandSongFingerprints(actual.Worst));
        Assert.DoesNotContain(actual.Best.Concat(actual.Worst), performance => performance.Score == 999_999);
    }

    [Fact]
    public void GetBandSongPerformanceExtremes_MissingPublishedProjectionFailsClosed()
    {
        SeedBandRankingsSource();

        var published = Db.GetBandSongPerformanceExtremes("Band_Duets", "p1:p2", limit: 1);
        var current = Db.GetBandSongPerformanceExtremes(
            "Band_Duets",
            "p1:p2",
            limit: 1,
            readMode: BandSongPerformanceReadMode.CurrentState);

        Assert.False(published.IsAvailable);
        Assert.Empty(published.Best);
        Assert.Empty(published.Worst);
        Assert.True(current.IsAvailable);
        Assert.NotEmpty(current.Best);
        Assert.NotEmpty(current.Worst);
    }

    [Fact]
    public void GetPublishedBandSongPerformances_DoesNotReadUnpublishedCandidateAtCommittedGeneration()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        var candidate = RebuildCurrentBandProjectionScope(
            scope.SongId,
            scope.BandType,
            scope.RankingScope,
            scope.ScopeComboId,
            publishOnSuccess: false);
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO scrape_publication_state (
                    id,
                    band_projection_generation,
                    updated_at)
                VALUES (
                    TRUE,
                    @generation,
                    now())
                ON CONFLICT (id) DO UPDATE SET
                    band_projection_generation =
                        EXCLUDED.band_projection_generation,
                    updated_at = EXCLUDED.updated_at;
                """;
            cmd.Parameters.AddWithValue(
                "generation",
                candidate.Generation);
            cmd.ExecuteNonQuery();
        }

        var result = Db.GetPublishedBandSongPerformances(
            scope.BandType,
            "p1:p2");

        Assert.False(result.IsAvailable);
        Assert.Empty(result.Entries);
    }

    [Fact]
    public void GetSongBandLeaderboard_ReadsReadyDuetsCurrentProjection()
    {
        SeedBandRankingsSource();
        RebuildCurrentBandProjectionScope("song_0", "Band_Duets", "overall", string.Empty);
        DeleteBandEntries("Band_Duets");

        var (entries, totalEntries) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);
        var (secondPageEntries, secondPageTotalEntries) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 1, offset: 1);
        var selectedPlayerEntry = Db.GetSongBandLeaderboardEntryForAccount("song_0", "Band_Duets", "p1");

        Assert.Equal(2, totalEntries);
        Assert.Equal(2, entries.Count);
        Assert.Equal("p1:p2", entries[0].TeamKey);
        Assert.Equal(1100, entries[0].Score);
        Assert.Equal(1, entries[0].Rank);
        Assert.Equal(2, secondPageTotalEntries);
        Assert.Equal("p3:p4", Assert.Single(secondPageEntries).TeamKey);
        Assert.NotNull(selectedPlayerEntry);
        Assert.Equal("p1:p2", selectedPlayerEntry.TeamKey);
        Assert.Equal(1100, selectedPlayerEntry.Score);
    }

    [Fact]
    public void GetSongBandLeaderboard_ReadsReadyTriosComboCurrentProjection()
    {
        SeedTriosBandRankingsSource();
        const string comboId = "Solo_Guitar+Solo_Bass+Solo_Drums";
        RebuildCurrentBandProjectionScope("trio_song", "Band_Trios", "combo", comboId);
        DeleteBandEntries("Band_Trios");

        var (entries, totalEntries) = Db.GetSongBandLeaderboard("trio_song", "Band_Trios", limit: 10, comboId: comboId);
        var selectedTeamEntry = Db.GetSongBandLeaderboardEntryForTeam("trio_song", "Band_Trios", "t1:t2:t3", comboId);

        Assert.Equal(2, totalEntries);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry => Assert.Equal(comboId, entry.ComboId));
        Assert.Equal("t1:t2:t3", entries[0].TeamKey);
        Assert.Equal(3000, entries[0].Score);
        Assert.NotNull(selectedTeamEntry);
        Assert.Equal(3000, selectedTeamEntry.Score);
    }

    [Fact]
    public void GetSongBandLeaderboard_ReadsReadyQuadCurrentProjection()
    {
        SeedQuadBandRankingsSource();
        RebuildCurrentBandProjectionScope("quad_song", "Band_Quad", "overall", string.Empty);
        DeleteBandEntries("Band_Quad");

        var (entries, totalEntries) = Db.GetSongBandLeaderboard("quad_song", "Band_Quad", limit: 10);
        var selectedPlayerEntry = Db.GetSongBandLeaderboardEntryForAccount("quad_song", "Band_Quad", "q1");
        var selectedTeamEntry = Db.GetSongBandLeaderboardEntryForTeam("quad_song", "Band_Quad", "q5:q6:q7:q8");

        Assert.Equal(2, totalEntries);
        Assert.Equal(2, entries.Count);
        Assert.Equal("q1:q2:q3:q4", entries[0].TeamKey);
        Assert.Equal(4000, entries[0].Score);
        Assert.NotNull(selectedPlayerEntry);
        Assert.Equal("q1:q2:q3:q4", selectedPlayerEntry.TeamKey);
        Assert.NotNull(selectedTeamEntry);
        Assert.Equal("q5:q6:q7:q8", selectedTeamEntry.TeamKey);
        Assert.Equal(3500, selectedTeamEntry.Score);
    }

    [Fact]
    public void GetSongBandLeaderboard_FallsBackWhenProjectionScopeIsUnpublished()
    {
        SeedBandRankingsSource();
        RebuildCurrentBandProjectionScope("song_0", "Band_Duets", "overall", string.Empty, publishOnSuccess: false);
        ForceCurrentBandProjectionTopTeam("song_0", "Band_Duets", "overall", string.Empty, "p3:p4", 9999);
        UpdateCurrentBandProjectionScopeStatus("song_0", "Band_Duets", "overall", string.Empty, "failed");

        var (entries, totalEntries) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);
        var selectedTeamEntry = Db.GetSongBandLeaderboardEntryForTeam("song_0", "Band_Duets", "p3:p4");

        Assert.Equal(2, totalEntries);
        Assert.Equal("p1:p2", entries[0].TeamKey);
        Assert.Equal(1100, entries[0].Score);
        Assert.NotNull(selectedTeamEntry);
        Assert.Equal(900, selectedTeamEntry.Score);
    }

    [Fact]
    public void GetSongBandLeaderboard_ProjectionRequiredDoesNotFallBackToBandEntries()
    {
        SeedBandRankingsSource();

        var (legacyEntries, legacyTotalEntries) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);
        var (entries, totalEntries) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10, requireCurrentProjection: true);
        var selectedPlayerEntry = Db.GetSongBandLeaderboardEntryForAccount("song_0", "Band_Duets", "p1", requireCurrentProjection: true);
        var selectedTeamEntry = Db.GetSongBandLeaderboardEntryForTeam("song_0", "Band_Duets", "p1:p2", requireCurrentProjection: true);

        Assert.NotEmpty(legacyEntries);
        Assert.True(legacyTotalEntries > 0);
        Assert.Empty(entries);
        Assert.Equal(0, totalEntries);
        Assert.Null(selectedPlayerEntry);
        Assert.Null(selectedTeamEntry);
    }

    [Fact]
    public async Task GetSongBandLeaderboard_IgnoresUnpublishedCandidateGeneration()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var published = RebuildCurrentBandProjectionScope(scope.SongId, scope.BandType, scope.RankingScope, scope.ScopeComboId);

        UpdateBandEntryScore("song_0", "Band_Duets", "p3:p4", 9999);
        var candidate = RebuildCurrentBandProjectionScope(scope.SongId, scope.BandType, scope.RankingScope, scope.ScopeComboId, publishOnSuccess: false);

        var (entriesBeforePublish, _) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);

        Assert.True(candidate.Generation > published.Generation);
        Assert.Equal("p1:p2", entriesBeforePublish[0].TeamKey);
        Assert.Equal(1100, entriesBeforePublish[0].Score);
        Assert.Equal(published.Generation, GetCurrentBandProjectionPublishedGeneration(scope));

        var publishResult = await CreateBandCurrentProjectionBuilder()
            .TryPublishGenerationAsync(candidate.Generation, [scope]);
        var (entriesAfterPublish, _) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);

        Assert.True(publishResult.Published);
        Assert.Equal(candidate.Generation, GetCurrentBandProjectionPublishedGeneration(scope));
        Assert.Equal("p3:p4", entriesAfterPublish[0].TeamKey);
        Assert.Equal(9999, entriesAfterPublish[0].Score);
    }

    [Fact]
    public async Task TryPublishGeneration_DoesNotAdvanceWhenRequiredScopeIsMissing()
    {
        var scope = new BandCurrentProjectionScopeKey("missing_song", "Band_Duets", "overall", string.Empty);

        var result = await CreateBandCurrentProjectionBuilder()
            .TryPublishGenerationAsync(123, [scope]);

        Assert.False(result.Published);
        Assert.Equal(1, result.MissingScopes);
        Assert.Equal(0, GetCurrentBandProjectionStateGeneration());
    }

    [Fact]
    public void RebuildScope_DoesNotPublishMissingUnpublishedScope()
    {
        var result = RebuildCurrentBandProjectionScope("missing_song", "Band_Duets", "overall", string.Empty);
        var scope = new BandCurrentProjectionScopeKey(result.SongId, result.BandType, result.RankingScope, result.ScopeComboId);

        Assert.False(result.SourceScopeExists);
        Assert.Null(GetCurrentBandProjectionPublishedGeneration(scope));
        Assert.Equal(0, GetCurrentBandProjectionStateGeneration());
    }

    [Fact]
    public async Task EnsureSchema_DoesNotPromoteReadyUnpublishedCandidates()
    {
        SeedBandRankingsSource();
        var firstScope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var secondScope = new BandCurrentProjectionScopeKey("song_1", "Band_Duets", "overall", string.Empty);
        var first = RebuildCurrentBandProjectionScope(firstScope.SongId, firstScope.BandType, firstScope.RankingScope, firstScope.ScopeComboId);
        var second = RebuildCurrentBandProjectionScope(secondScope.SongId, secondScope.BandType, secondScope.RankingScope, secondScope.ScopeComboId);
        ClearPublishedCurrentBandProjectionScopes(first.Generation);

        await CreateBandCurrentProjectionBuilder().EnsureSchemaAsync();

        Assert.True(second.Generation > first.Generation);
        Assert.Null(GetCurrentBandProjectionPublishedGeneration(firstScope));
        Assert.Null(GetCurrentBandProjectionPublishedGeneration(secondScope));
    }

    [Fact]
    public async Task EnsureSchema_BackfillsLegacyReadyScopesOnceWhenPublishedGenerationColumnIsMissing()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        var rebuilt = RebuildCurrentBandProjectionScope(
            scope.SongId,
            scope.BandType,
            scope.RankingScope,
            scope.ScopeComboId);

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                DROP INDEX ix_bcps_promote_pending;
                DROP INDEX ix_bcps_scope_published;
                ALTER TABLE band_current_projection_scope
                    DROP COLUMN published_generation;
                """;
            cmd.ExecuteNonQuery();
        }

        await CreateBandCurrentProjectionBuilder()
            .EnsureSchemaAsync();

        Assert.Equal(
            rebuilt.Generation,
            GetCurrentBandProjectionPublishedGeneration(scope));
    }

    [Fact]
    public async Task TryPublishGeneration_DoesNotAdvanceWhenRequiredScopeFailed()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var published = RebuildCurrentBandProjectionScope(scope.SongId, scope.BandType, scope.RankingScope, scope.ScopeComboId);
        UpdateBandEntryScore("song_0", "Band_Duets", "p3:p4", 9999);
        var candidate = RebuildCurrentBandProjectionScope(scope.SongId, scope.BandType, scope.RankingScope, scope.ScopeComboId, publishOnSuccess: false);
        UpdateCurrentBandProjectionScopeStatus(scope.SongId, scope.BandType, scope.RankingScope, scope.ScopeComboId, "failed");

        var result = await CreateBandCurrentProjectionBuilder()
            .TryPublishGenerationAsync(candidate.Generation, [scope]);
        var (entries, _) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);

        Assert.False(result.Published);
        Assert.Equal(1, result.FailedScopes);
        Assert.Equal(published.Generation, GetCurrentBandProjectionPublishedGeneration(scope));
        Assert.Equal("p1:p2", entries[0].TeamKey);
        Assert.Equal(1100, entries[0].Score);
    }

    [Fact]
    public async Task TryPublishGeneration_PublishesReadyScopeWhenSiblingScopeFailed()
    {
        SeedBandRankingsSource();
        var readyScope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var failedScope = new BandCurrentProjectionScopeKey("song_1", "Band_Duets", "overall", string.Empty);
        RebuildCurrentBandProjectionScope(readyScope.SongId, readyScope.BandType, readyScope.RankingScope, readyScope.ScopeComboId);
        var failedPublished = RebuildCurrentBandProjectionScope(failedScope.SongId, failedScope.BandType, failedScope.RankingScope, failedScope.ScopeComboId);

        UpdateBandEntryScore("song_0", "Band_Duets", "p3:p4", 9999);
        UpdateBandEntryScore("song_1", "Band_Duets", "p1:p2", 9999);
        var staged = await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync(
                [readyScope, failedScope],
                new BandCurrentProjectionRebuildOptions { PublishOnSuccess = false, SkipUnchangedScopes = false });
        var candidateGeneration = Assert.Single(staged.Scopes.Select(static scope => scope.Generation).Distinct());
        UpdateCurrentBandProjectionScopeStatus(failedScope.SongId, failedScope.BandType, failedScope.RankingScope, failedScope.ScopeComboId, "failed");

        var publish = await CreateBandCurrentProjectionBuilder()
            .TryPublishGenerationAsync(candidateGeneration, [readyScope, failedScope]);
        var (readyEntries, _) = Db.GetSongBandLeaderboard("song_0", "Band_Duets", limit: 10);
        var readyAccountEntry = Db.GetSongBandLeaderboardEntryForAccount("song_0", "Band_Duets", "p3");
        var readyTeamEntry = Db.GetSongBandLeaderboardEntryForTeam("song_0", "Band_Duets", "p3:p4");
        var (failedEntries, _) = Db.GetSongBandLeaderboard("song_1", "Band_Duets", limit: 10);
        var failedTeamEntry = Db.GetSongBandLeaderboardEntryForTeam("song_1", "Band_Duets", "p1:p2");

        Assert.True(publish.Published);
        Assert.Equal(2, publish.ScopeCount);
        Assert.Equal(1, publish.ReadyScopes);
        Assert.Equal(1, publish.PublishedScopes);
        Assert.Equal(1, publish.FailedScopes);
        Assert.Equal(0, publish.MissingScopes);
        Assert.Equal(candidateGeneration, GetCurrentBandProjectionPublishedGeneration(readyScope));
        Assert.Equal(failedPublished.Generation, GetCurrentBandProjectionPublishedGeneration(failedScope));
        Assert.Equal("p3:p4", readyEntries[0].TeamKey);
        Assert.Equal(9999, readyEntries[0].Score);
        Assert.NotNull(readyAccountEntry);
        Assert.Equal(9999, readyAccountEntry.Score);
        Assert.NotNull(readyTeamEntry);
        Assert.Equal(9999, readyTeamEntry.Score);
        Assert.Equal("p3:p4", failedEntries[0].TeamKey);
        Assert.Equal(1300, failedEntries[0].Score);
        Assert.NotNull(failedTeamEntry);
        Assert.Equal(1200, failedTeamEntry.Score);
    }

    [Fact]
    public async Task RefreshScopes_CleansFailedUnpublishedCandidateRows()
    {
        SeedBandRankingsSource();
        var refreshScope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var failedScope = new BandCurrentProjectionScopeKey("song_1", "Band_Duets", "overall", string.Empty);
        RebuildCurrentBandProjectionScope(refreshScope.SongId, refreshScope.BandType, refreshScope.RankingScope, refreshScope.ScopeComboId);
        RebuildCurrentBandProjectionScope(failedScope.SongId, failedScope.BandType, failedScope.RankingScope, failedScope.ScopeComboId);

        UpdateBandEntryScore("song_1", "Band_Duets", "p1:p2", 9999);
        var staged = await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync(
                [failedScope],
                new BandCurrentProjectionRebuildOptions { PublishOnSuccess = false, SkipUnchangedScopes = false });
        var failedGeneration = Assert.Single(staged.Scopes.Select(static result => result.Generation).Distinct());
        UpdateCurrentBandProjectionScopeStatus(failedScope.SongId, failedScope.BandType, failedScope.RankingScope, failedScope.ScopeComboId, "failed");
        var failedCandidateRowsBeforeCleanup = CountCurrentBandProjectionRows(failedScope, failedGeneration);

        UpdateBandEntryScore("song_0", "Band_Duets", "p3:p4", 9999);
        var refreshed = await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync([refreshScope], new BandCurrentProjectionRebuildOptions { SkipUnchangedScopes = false });
        var publishedGeneration = Assert.Single(refreshed.Scopes.Select(static result => result.Generation).Distinct());

        Assert.True(staged.InsertedRows > 0);
        Assert.True(failedCandidateRowsBeforeCleanup > 0);
        Assert.True(refreshed.PublishResult.Published);
        Assert.True(refreshed.CandidateRowsDeleted > 0);
        Assert.Equal(0, CountCurrentBandProjectionRows(failedScope, failedGeneration));
        Assert.Equal(publishedGeneration, GetCurrentBandProjectionPublishedGeneration(refreshScope));
        Assert.True(CountCurrentBandProjectionRows(refreshScope, publishedGeneration) > 0);
    }

    [Fact]
    public async Task RefreshScopes_SkipUnchangedCommitsAfterFilterReaderIsDisposed()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);

        var result = await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync([scope], new BandCurrentProjectionRebuildOptions { SkipUnchangedScopes = true });

        var generation = Assert.Single(result.Scopes.Select(static refreshedScope => refreshedScope.Generation).Distinct());
        Assert.True(result.PublishResult.Published);
        Assert.Equal(generation, GetCurrentBandProjectionPublishedGeneration(scope));
        Assert.True(CountCurrentBandProjectionRows(scope, generation) > 0);
    }

    [Fact]
    public async Task RefreshScopes_SkipUnchangedKeepsRegisteredReadyCandidateAsCurrent()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var published = RebuildCurrentBandProjectionScope(scope.SongId, scope.BandType, scope.RankingScope, scope.ScopeComboId);

        UpdateBandEntryScore("song_0", "Band_Duets", "p3:p4", 9999);
        var staged = await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync([scope], new BandCurrentProjectionRebuildOptions { PublishOnSuccess = false, SkipUnchangedScopes = false });
        var stagedGeneration = Assert.Single(staged.Scopes.Select(static result => result.Generation).Distinct());
        Assert.Equal(published.Generation, GetCurrentBandProjectionPublishedGeneration(scope));

        var refreshed = await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync([scope], new BandCurrentProjectionRebuildOptions { SkipUnchangedScopes = true });
        Assert.Equal(0, refreshed.ScopeCount);
        Assert.False(refreshed.PublishResult.Published);
        Assert.Equal(published.Generation, GetCurrentBandProjectionPublishedGeneration(scope));
        Assert.True(CountCurrentBandProjectionRows(scope, published.Generation) > 0);
        Assert.True(CountCurrentBandProjectionRows(scope, stagedGeneration) > 0);
    }

    [Fact]
    public async Task RefreshScopes_SourceChangedRegisteredCandidateIsRebuilt()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        RebuildCurrentBandProjectionScope(
            scope.SongId,
            scope.BandType,
            scope.RankingScope,
            scope.ScopeComboId);
        await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync(
                [scope],
                new BandCurrentProjectionRebuildOptions
                {
                    PublishOnSuccess = false,
                    SkipUnchangedScopes = false,
                });
        await Task.Delay(10);
        UpdateBandEntryScore(
            scope.SongId,
            scope.BandType,
            "p3:p4",
            12_345);

        var rebuilt =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [scope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = true,
                    });

        Assert.Equal(1, rebuilt.ScopeCount);
        Assert.Single(rebuilt.Scopes);
    }

    [Fact]
    public async Task RefreshScopes_FailedBuildDoesNotAdvanceCandidateGeneration()
    {
        SeedBandRankingsSource();
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE FUNCTION reject_band_projection_build()
                RETURNS trigger
                LANGUAGE plpgsql
                AS $$
                BEGIN
                    IF NEW.song_id = 'song_0' THEN
                        RAISE EXCEPTION 'forced projection build failure';
                    END IF;
                    RETURN NEW;
                END
                $$;
                CREATE TRIGGER reject_band_projection_build
                BEFORE INSERT ON current_band_leaderboard_entries
                FOR EACH ROW
                EXECUTE FUNCTION reject_band_projection_build();
                """;
            cmd.ExecuteNonQuery();
        }

        var result =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [
                        new BandCurrentProjectionScopeKey(
                            "song_0",
                            "Band_Duets",
                            "overall",
                            string.Empty),
                    ],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });

        Assert.Equal(1, result.PublishResult.FailedScopes);
        Assert.Empty(result.Scopes);
        using var connAfter = _fixture.DataSource.OpenConnection();
        using var state = connAfter.CreateCommand();
        state.CommandText = """
            SELECT candidate_generation
            FROM band_current_projection_state
            WHERE id = TRUE;
            """;
        var candidateGeneration = state.ExecuteScalar();
        Assert.True(candidateGeneration is null or DBNull);
    }

    [Fact]
    public async Task PublicationCommit_PromotesBandPointersWithoutDeletingSupersededRows()
    {
        SeedBandRankingsSource();
        var updatedScope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        var newScope = new BandCurrentProjectionScopeKey(
            "song_1",
            "Band_Duets",
            "overall",
            string.Empty);
        var previouslyPublished =
            RebuildCurrentBandProjectionScope(
                updatedScope.SongId,
                updatedScope.BandType,
                updatedScope.RankingScope,
                updatedScope.ScopeComboId);
        UpdateBandEntryScore(
            updatedScope.SongId,
            updatedScope.BandType,
            "p3:p4",
            15_000);
        var staged =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [updatedScope, newScope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });
        var candidateGeneration =
            Assert.Single(
                staged.Scopes
                    .Select(static result => result.Generation)
                    .Distinct());
        var oldRows =
            CountCurrentBandProjectionRows(
                updatedScope,
                previouslyPublished.Generation);
        var scrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(
            scrapeId,
            songsScraped: 2,
            totalEntries: 6,
            totalRequests: 1,
            totalBytes: 100);
        var preparation = Db.PrepareScrapePublication(
            scrapeId,
            promoteCachedResponses: false);

        Db.CommitPreparedScrapePublication(preparation);

        Assert.True(oldRows > 0);
        Assert.Equal(
            oldRows,
            CountCurrentBandProjectionRows(
                updatedScope,
                previouslyPublished.Generation));
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                state.current_generation,
                state.candidate_generation,
                state.row_count,
                state.scope_count,
                state.last_scope_rebuilt_at,
                publication.band_projection_generation,
                updated_scope.prune_pending,
                updated_scope.published_generation,
                new_scope.prune_pending,
                new_scope.published_generation
            FROM band_current_projection_state state
            CROSS JOIN scrape_publication_state publication
            JOIN band_current_projection_scope updated_scope
              ON updated_scope.song_id = 'song_0'
             AND updated_scope.band_type = 'Band_Duets'
             AND updated_scope.ranking_scope = 'overall'
             AND updated_scope.scope_combo_id = ''
            JOIN band_current_projection_scope new_scope
              ON new_scope.song_id = 'song_1'
             AND new_scope.band_type = 'Band_Duets'
             AND new_scope.ranking_scope = 'overall'
             AND new_scope.scope_combo_id = ''
            WHERE state.id = TRUE
              AND publication.id = TRUE;
            """;
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(
            candidateGeneration,
            reader.GetInt64(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal(5, reader.GetInt64(2));
        Assert.Equal(2, reader.GetInt64(3));
        Assert.False(reader.IsDBNull(4));
        Assert.Equal(candidateGeneration, reader.GetInt64(5));
        Assert.True(reader.GetBoolean(6));
        Assert.Equal(candidateGeneration, reader.GetInt64(7));
        Assert.False(reader.GetBoolean(8));
        Assert.Equal(candidateGeneration, reader.GetInt64(9));
    }

    [Fact]
    public async Task PublicationCommit_SkipsZeroRowNeverPublishedScopeButPersistsEffectiveGeneration()
    {
        var scope = new BandCurrentProjectionScopeKey(
            "missing-song",
            "Band_Duets",
            "overall",
            string.Empty);
        var staged =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [scope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });
        var candidateGeneration =
            Assert.Single(
                staged.Scopes
                    .Select(static result => result.Generation)
                    .Distinct());
        var scrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(
            scrapeId,
            songsScraped: 1,
            totalEntries: 0,
            totalRequests: 1,
            totalBytes: 1);
        var preparation = Db.PrepareScrapePublication(
            scrapeId,
            promoteCachedResponses: false);

        Db.CommitPreparedScrapePublication(preparation);

        Assert.Null(
            GetCurrentBandProjectionPublishedGeneration(scope));
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT state.current_generation,
                   state.row_count,
                   state.scope_count,
                   publication.band_projection_generation
            FROM band_current_projection_state state
            CROSS JOIN scrape_publication_state publication
            WHERE state.id = TRUE
              AND publication.id = TRUE;
            """;
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(candidateGeneration, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt64(2));
        Assert.Equal(candidateGeneration, reader.GetInt64(3));
    }

    [Fact]
    public async Task PublicationCommit_ThrowsRetryableBusyWhenBandGenerationChangesAfterPreparation()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        var staged =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [scope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });
        var candidateGeneration =
            Assert.Single(
                staged.Scopes
                    .Select(static result => result.Generation)
                    .Distinct());
        var scrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(
            scrapeId,
            songsScraped: 1,
            totalEntries: 1,
            totalRequests: 1,
            totalBytes: 1);
        var preparation = Db.PrepareScrapePublication(
            scrapeId,
            promoteCachedResponses: false);
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE band_current_projection_state
                SET candidate_generation = @advancedGeneration,
                    updated_at = now()
                WHERE id = TRUE;
                """;
            cmd.Parameters.AddWithValue(
                "advancedGeneration",
                candidateGeneration + 1);
            cmd.ExecuteNonQuery();
        }

        var busy = Assert.Throws<PublicationCommitBusyException>(
            () => Db.CommitPreparedScrapePublication(preparation));
        Assert.True(busy.RequiresReprepare);

        var refreshedPreparation = Db.PrepareScrapePublication(
            scrapeId,
            promoteCachedResponses: false);
        Assert.Equal(
            candidateGeneration + 1,
            refreshedPreparation.BandProjectionGeneration);
        Db.CommitPreparedScrapePublication(refreshedPreparation);

        Assert.Equal(
            candidateGeneration + 1,
            GetCurrentBandProjectionStateGeneration());
    }

    [Fact]
    public async Task PromoteBandProjectionGeneration_PreservesHigherCandidateGenerationAndExactLastScopeRebuiltAt()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        var staged =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [scope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });
        var firstGeneration =
            Assert.Single(
                staged.Scopes
                    .Select(static result => result.Generation)
                    .Distinct());
        var firstRebuiltAt = new DateTime(
            2026,
            5,
            1,
            12,
            0,
            0,
            DateTimeKind.Utc);
        var newerRebuiltAt = firstRebuiltAt.AddHours(2);
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE band_current_projection_scope
                SET last_rebuilt_at = @firstRebuiltAt
                WHERE song_id = 'song_0'
                  AND band_type = 'Band_Duets'
                  AND ranking_scope = 'overall'
                  AND scope_combo_id = '';
                UPDATE band_current_projection_state
                SET candidate_generation = @higherCandidate
                WHERE id = TRUE;
                """;
            cmd.Parameters.AddWithValue("firstRebuiltAt", firstRebuiltAt);
            cmd.Parameters.AddWithValue(
                "higherCandidate",
                firstGeneration + 5);
            cmd.ExecuteNonQuery();
        }

        // Promoting @generation = firstGeneration while candidate_generation is higher
        // must preserve candidate_generation and set last_scope_rebuilt_at to firstRebuiltAt.
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var tx = conn.BeginTransaction())
        {
            var effective =
                MetaDatabase.PromoteBandProjectionGenerationForTesting(
                    conn,
                    tx,
                    firstGeneration);
            Assert.Equal(firstGeneration, effective);
            tx.Commit();
        }

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT current_generation,
                       candidate_generation,
                       last_scope_rebuilt_at
                FROM band_current_projection_state
                WHERE id = TRUE;
                """;
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(firstGeneration, reader.GetInt64(0));
            Assert.Equal(firstGeneration + 5, reader.GetInt64(1));
            Assert.Equal(firstRebuiltAt, reader.GetDateTime(2));
        }

        // An empty-delta promotion must preserve last_scope_rebuilt_at unchanged.
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var tx = conn.BeginTransaction())
        {
            var effective =
                MetaDatabase.PromoteBandProjectionGenerationForTesting(
                    conn,
                    tx,
                    firstGeneration + 1);
            Assert.Equal(firstGeneration + 1, effective);
            tx.Commit();
        }

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT candidate_generation,
                       last_scope_rebuilt_at
                FROM band_current_projection_state
                WHERE id = TRUE;
                """;
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(firstGeneration + 5, reader.GetInt64(0));
            Assert.Equal(firstRebuiltAt, reader.GetDateTime(1));
        }

        // Promoting a scope with a newer last_rebuilt_at advances last_scope_rebuilt_at via GREATEST.
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE band_current_projection_scope
                SET projection_generation = @nextGeneration,
                    last_rebuilt_at = @newerRebuiltAt,
                    status = 'ready'
                WHERE song_id = 'song_0'
                  AND band_type = 'Band_Duets'
                  AND ranking_scope = 'overall'
                  AND scope_combo_id = '';
                """;
            cmd.Parameters.AddWithValue(
                "nextGeneration",
                firstGeneration + 5);
            cmd.Parameters.AddWithValue("newerRebuiltAt", newerRebuiltAt);
            cmd.ExecuteNonQuery();
        }

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var tx = conn.BeginTransaction())
        {
            var effective =
                MetaDatabase.PromoteBandProjectionGenerationForTesting(
                    conn,
                    tx,
                    firstGeneration + 5);
            Assert.Equal(firstGeneration + 5, effective);
            tx.Commit();
        }

        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT current_generation,
                       candidate_generation,
                       last_scope_rebuilt_at
                FROM band_current_projection_state
                WHERE id = TRUE;
                """;
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(firstGeneration + 5, reader.GetInt64(0));
            Assert.True(reader.IsDBNull(1));
            Assert.Equal(newerRebuiltAt, reader.GetDateTime(2));
        }
    }

    [Fact]
    public async Task RefreshGlobalState_DoesNotLowerCommittedGeneration()
    {
        SeedBandRankingsSource();
        using (var conn = _fixture.DataSource.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO band_current_projection_state (
                    id,
                    current_generation,
                    updated_at)
                VALUES (TRUE, 999, now())
                ON CONFLICT (id) DO UPDATE SET
                    current_generation = 999,
                    updated_at = now();
                """;
            cmd.ExecuteNonQuery();
        }

        await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync(
                [
                    new BandCurrentProjectionScopeKey(
                        "song_0",
                        "Band_Duets",
                        "overall",
                        string.Empty),
                ],
                new BandCurrentProjectionRebuildOptions
                {
                    PublishOnSuccess = false,
                    SkipUnchangedScopes = false,
                });

        Assert.Equal(999, GetCurrentBandProjectionStateGeneration());
    }

    [Fact]
    public void PruneSupersededBandProjectionEntries_PreservesPublishedAndCandidateGenerationsAcrossBands()
    {
        foreach (var bandType in BandInstrumentMapping.AllBandTypes)
        {
            SeedPruneScope(
                bandType,
                $"prune-{bandType}",
                publishedGeneration: 10,
                projectionGeneration: 20,
                prunePending: true);
        }

        var result =
            Db.PruneSupersededBandProjectionEntries();

        Assert.True(result.Completed);
        Assert.Equal(3, result.DeletedRows);
        Assert.Equal(3, result.ClearedScopes);
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COUNT(*) FILTER (WHERE prune_pending),
                   (
                       SELECT COUNT(*)
                       FROM current_band_leaderboard_entries
                       WHERE song_id LIKE 'prune-%'
                   ),
                   (
                       SELECT COUNT(*)
                       FROM current_band_leaderboard_entries
                       WHERE song_id LIKE 'prune-%'
                         AND projection_generation = 5
                   )
            FROM band_current_projection_scope
            WHERE song_id LIKE 'prune-%';
            """;
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(3, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(6, reader.GetInt64(2));
        Assert.Equal(0, reader.GetInt64(3));
    }

    [Fact]
    public void PruneSupersededBandProjectionEntries_HonorsRowBudgetAcrossBatches()
    {
        for (var index = 0; index < 3; index++)
        {
            SeedPruneScope(
                "Band_Duets",
                $"budget-{index}",
                publishedGeneration: 10,
                projectionGeneration: 20,
                prunePending: true,
                rowCount: 30_000,
                publishedRowCount: 30_000);
        }

        var batchSizes = new ConcurrentBag<int>();
        Db.BandProjectionPruneBeforeClearTestHook =
            (_, scopeCount) => batchSizes.Add(scopeCount);

        var result =
            Db.PruneSupersededBandProjectionEntries();

        Assert.True(result.Completed);
        Assert.Equal(3, result.ClearedScopes);
        Assert.Equal(3, batchSizes.Count);
        Assert.All(
            batchSizes,
            static scopeCount => Assert.Equal(1, scopeCount));
    }

    [Fact]
    public void PruneSupersededBandProjectionEntries_DoesNotClearFlagAfterConcurrentScopeChange()
    {
        SeedPruneScope(
            "Band_Duets",
            "guarded-prune",
            publishedGeneration: 10,
            projectionGeneration: 20,
            prunePending: true);
        var changes = 0;
        Db.BandProjectionPruneBeforeClearTestHook =
            (bandType, _) =>
            {
                if (!string.Equals(
                        bandType,
                        "Band_Duets",
                        StringComparison.Ordinal))
                {
                    return;
                }

                Interlocked.Increment(ref changes);
                using var conn =
                    _fixture.DataSource.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE band_current_projection_scope
                    SET projection_generation =
                            projection_generation + 1,
                        updated_at = now()
                    WHERE song_id = 'guarded-prune'
                      AND band_type = 'Band_Duets';
                    """;
                cmd.ExecuteNonQuery();
            };

        var result =
            Db.PruneSupersededBandProjectionEntries();

        Assert.False(result.Completed);
        Assert.Equal(3, changes);
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT prune_pending, projection_generation
            FROM band_current_projection_scope
            WHERE song_id = 'guarded-prune'
              AND band_type = 'Band_Duets';
            """;
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.True(reader.GetBoolean(0));
        Assert.Equal(23, reader.GetInt64(1));
    }

    [Fact]
    public async Task FailedPublicationCleanup_ClearsBandCandidateAndMarksUnpublishedScopesForPrune()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        await CreateBandCurrentProjectionBuilder()
            .RefreshScopesAsync(
                [scope],
                new BandCurrentProjectionRebuildOptions
                {
                    PublishOnSuccess = false,
                    SkipUnchangedScopes = false,
                });
        var scrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(
            scrapeId,
            songsScraped: 1,
            totalEntries: 1,
            totalRequests: 1,
            totalBytes: 1);
        Db.PrepareScrapePublication(
            scrapeId,
            promoteCachedResponses: false);
        var observed = false;
        Db.FailedPublicationBandCandidateCleanupTestHook =
            () =>
            {
                using var conn =
                    _fixture.DataSource.OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT state.candidate_generation,
                           scope.prune_pending,
                           scope.projection_generation,
                           scope.last_rebuilt_at,
                           (
                               SELECT COUNT(*)
                               FROM current_band_leaderboard_entries
                               WHERE song_id = 'song_0'
                                 AND band_type = 'Band_Duets'
                           )
                    FROM band_current_projection_state state
                    CROSS JOIN band_current_projection_scope scope
                    WHERE state.id = TRUE
                      AND scope.song_id = 'song_0'
                      AND scope.band_type = 'Band_Duets'
                      AND scope.ranking_scope = 'overall'
                      AND scope.scope_combo_id = '';
                    """;
                using var reader = cmd.ExecuteReader();
                Assert.True(reader.Read());
                observed =
                    reader.IsDBNull(0)
                    && reader.GetBoolean(1)
                    && reader.GetInt64(2) == 0
                    && reader.IsDBNull(3)
                    && reader.GetInt64(4) > 0;
            };

        Db.FailScrapeRun(
            scrapeId,
            "test",
            "forced publication failure");

        Assert.True(observed);
        using var verifyConn = _fixture.DataSource.OpenConnection();
        using var verifyCmd = verifyConn.CreateCommand();
        verifyCmd.CommandText = """
            SELECT scope.prune_pending,
                   scope.projection_generation,
                   scope.published_generation,
                   scope.last_rebuilt_at,
                   (
                       SELECT COUNT(*)
                       FROM current_band_leaderboard_entries
                       WHERE song_id = 'song_0'
                         AND band_type = 'Band_Duets'
                   )
            FROM band_current_projection_scope scope
            WHERE scope.song_id = 'song_0'
              AND scope.band_type = 'Band_Duets'
              AND scope.ranking_scope = 'overall'
              AND scope.scope_combo_id = '';
            """;
        using var verifyReader = verifyCmd.ExecuteReader();
        Assert.True(verifyReader.Read());
        Assert.False(verifyReader.GetBoolean(0));
        Assert.Equal(0, verifyReader.GetInt64(1));
        Assert.True(verifyReader.IsDBNull(2));
        Assert.True(verifyReader.IsDBNull(3));
        Assert.Equal(0, verifyReader.GetInt64(4));
    }

    [Fact]
    public async Task FailedPublicationCleanup_PreservesPreviouslyPublishedBandScopeAndPrunesFailedCandidate()
    {
        SeedBandRankingsSource();
        var scope = new BandCurrentProjectionScopeKey(
            "song_0",
            "Band_Duets",
            "overall",
            string.Empty);
        var initialStage =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [scope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });
        var publishedGeneration =
            Assert.Single(
                initialStage.Scopes
                    .Select(static result => result.Generation)
                    .Distinct());
        var firstScrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(
            firstScrapeId,
            songsScraped: 1,
            totalEntries: 1,
            totalRequests: 1,
            totalBytes: 1);
        var firstPrep = Db.PrepareScrapePublication(
            firstScrapeId,
            promoteCachedResponses: false);
        Db.CommitPreparedScrapePublication(firstPrep);

        // Stage a second candidate on top of the published generation, then fail the scrape.
        var failedStage =
            await CreateBandCurrentProjectionBuilder()
                .RefreshScopesAsync(
                    [scope],
                    new BandCurrentProjectionRebuildOptions
                    {
                        PublishOnSuccess = false,
                        SkipUnchangedScopes = false,
                    });
        var failedCandidateGeneration =
            Assert.Single(
                failedStage.Scopes
                    .Select(static result => result.Generation)
                    .Distinct());
        Assert.True(failedCandidateGeneration > publishedGeneration);

        var secondScrapeId = Db.StartScrapeRun();
        Db.CompleteScrapeRun(
            secondScrapeId,
            songsScraped: 1,
            totalEntries: 1,
            totalRequests: 1,
            totalBytes: 1);
        Db.PrepareScrapePublication(
            secondScrapeId,
            promoteCachedResponses: false);

        Db.FailScrapeRun(
            secondScrapeId,
            "test",
            "forced second publication failure");

        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT state.current_generation,
                   state.candidate_generation,
                   scope.published_generation,
                   scope.projection_generation,
                   scope.status,
                   scope.prune_pending,
                   scope.last_rebuilt_at,
                   (
                       SELECT COUNT(*)
                       FROM current_band_leaderboard_entries
                       WHERE song_id = 'song_0'
                         AND band_type = 'Band_Duets'
                         AND projection_generation = @publishedGeneration
                   ),
                   (
                       SELECT COUNT(*)
                       FROM current_band_leaderboard_entries
                       WHERE song_id = 'song_0'
                         AND band_type = 'Band_Duets'
                         AND projection_generation = @failedGeneration
                   )
            FROM band_current_projection_state state
            CROSS JOIN band_current_projection_scope scope
            WHERE state.id = TRUE
              AND scope.song_id = 'song_0'
              AND scope.band_type = 'Band_Duets'
              AND scope.ranking_scope = 'overall'
              AND scope.scope_combo_id = '';
            """;
        cmd.Parameters.AddWithValue("publishedGeneration", publishedGeneration);
        cmd.Parameters.AddWithValue("failedGeneration", failedCandidateGeneration);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(publishedGeneration, reader.GetInt64(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal(publishedGeneration, reader.GetInt64(2));
        Assert.Equal(publishedGeneration, reader.GetInt64(3));
        Assert.Equal("ready", reader.GetString(4));
        Assert.False(reader.GetBoolean(5));
        Assert.True(reader.IsDBNull(6));
        Assert.True(reader.GetInt64(7) > 0);
        Assert.Equal(0, reader.GetInt64(8));
    }

    [Fact]
    public async Task RebuildAll_WithBandTypeFilterPrunesOnlyThatBandType()
    {
        SeedBandRankingsSource();
        SeedQuadBandRankingsSource();
        var duetScope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        var quadScope = new BandCurrentProjectionScopeKey("quad_song", "Band_Quad", "overall", string.Empty);
        var duetPublished = RebuildCurrentBandProjectionScope(duetScope.SongId, duetScope.BandType, duetScope.RankingScope, duetScope.ScopeComboId);
        RebuildCurrentBandProjectionScope(quadScope.SongId, quadScope.BandType, quadScope.RankingScope, quadScope.ScopeComboId);
        DeleteBandEntriesForSong(quadScope.SongId, quadScope.BandType);

        var rebuild = await CreateBandCurrentProjectionBuilder()
            .RebuildAllAsync(new BandCurrentProjectionRebuildOptions { BandTypes = ["Band_Quad"] });

        Assert.True(rebuild.OrphanedRowsDeleted > 0);
        Assert.Null(GetCurrentBandProjectionPublishedGeneration(quadScope));
        Assert.Equal(duetPublished.Generation, GetCurrentBandProjectionPublishedGeneration(duetScope));
        Assert.True(CountCurrentBandProjectionRows(duetScope, duetPublished.Generation) > 0);
    }

    [Fact]
    public async Task RebuildAll_PrunesPublishedScopeMissingFromCurrentSource()
    {
        SeedBandRankingsSource();
        var staleScope = new BandCurrentProjectionScopeKey("song_0", "Band_Duets", "overall", string.Empty);
        RebuildCurrentBandProjectionScope(staleScope.SongId, staleScope.BandType, staleScope.RankingScope, staleScope.ScopeComboId);
        DeleteBandEntriesForSong(staleScope.SongId, staleScope.BandType);

        var rebuild = await CreateBandCurrentProjectionBuilder()
            .RebuildAllAsync(new BandCurrentProjectionRebuildOptions());
        var (entries, totalEntries) = Db.GetSongBandLeaderboard(staleScope.SongId, staleScope.BandType, limit: 10);

        Assert.True(rebuild.OrphanedRowsDeleted > 0);
        Assert.Null(GetCurrentBandProjectionPublishedGeneration(staleScope));
        Assert.Empty(entries);
        Assert.Equal(0, totalEntries);
    }

    private int CountBandHistoryRows(string tableName, string bandType, DateOnly? snapshotDate = null)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        var dateFilter = snapshotDate.HasValue ? " AND snapshot_date = @snapshotDate" : string.Empty;
        cmd.CommandText = $"SELECT COUNT(*) FROM {BandRankingStorageNames.QuoteIdentifier(tableName)} WHERE band_type = @bandType{dateFilter}";
        cmd.Parameters.AddWithValue("bandType", bandType);
        if (snapshotDate.HasValue)
            cmd.Parameters.AddWithValue("snapshotDate", snapshotDate.Value);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private bool TableExists(string tableName)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT to_regclass(@tableName) IS NOT NULL";
        cmd.Parameters.AddWithValue("tableName", $"public.{tableName}");
        return Convert.ToBoolean(cmd.ExecuteScalar() ?? false);
    }

    private bool ColumnExists(string tableName, string columnName)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name = @tableName
                  AND column_name = @columnName);";
        cmd.Parameters.AddWithValue("tableName", tableName);
        cmd.Parameters.AddWithValue("columnName", columnName);
        return Convert.ToBoolean(cmd.ExecuteScalar() ?? false);
    }

    private BandRankingMetadataCounts GetCurrentBandRankingMetadata(string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $@"
            SELECT COUNT(*)::int,
                   COUNT(*) FILTER (WHERE ranking_generation > 0)::int,
                   COUNT(*) FILTER (WHERE row_fingerprint <> '')::int,
                   COUNT(DISTINCT ranking_generation)::int,
                   MAX(ranking_generation)
            FROM {BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentRankingTable(bandType))}
            WHERE band_type = @bandType;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new BandRankingMetadataCounts(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt64(4));
    }

    private string GetBandRankingGenerationStatus(long generationId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status FROM band_team_ranking_generation WHERE generation_id = @generationId";
        cmd.Parameters.AddWithValue("generationId", generationId);
        return (string)cmd.ExecuteScalar()!;
    }

    private long GetBandRankingGenerationRowCount(long generationId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT row_count FROM band_team_ranking_generation WHERE generation_id = @generationId";
        cmd.Parameters.AddWithValue("generationId", generationId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private int CountV2LatestRowsWithGenerationAndFingerprint(string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT COUNT(*)
            FROM band_team_rank_history_latest_v2
            WHERE band_type = @bandType
              AND snapshot_date = @snapshotDate
              AND generation_id > 0
              AND row_fingerprint <> '';";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void DeleteV2BandHistory(string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            DELETE FROM band_team_rank_history_latest_v2 WHERE band_type = @bandType;
            DELETE FROM band_team_rank_history_points_v2 WHERE band_type = @bandType;
            DELETE FROM band_team_rank_history_snapshot_v2 WHERE band_type = @bandType;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.ExecuteNonQuery();
    }

    private void DeleteLegacyBandHistory(string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            DELETE FROM band_team_rank_history_latest WHERE band_type = @bandType;
            DELETE FROM band_team_rank_history_points WHERE band_type = @bandType;
            DELETE FROM band_team_rank_history WHERE band_type = @bandType;
            DELETE FROM band_team_ranking_stats_history WHERE band_type = @bandType;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.ExecuteNonQuery();
    }

    private void DeleteOneBandHistoryRow(string tableName, string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH selected AS (
                SELECT ctid
                FROM {BandRankingStorageNames.QuoteIdentifier(tableName)}
                WHERE band_type = @bandType
                  AND snapshot_date = @snapshotDate
                ORDER BY ranking_scope, combo_id, team_key
                LIMIT 1
            )
            DELETE FROM {BandRankingStorageNames.QuoteIdentifier(tableName)} target
            USING selected
            WHERE target.ctid = selected.ctid;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    private void DeleteBandHistorySnapshotRows(string tableName, string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            DELETE FROM {BandRankingStorageNames.QuoteIdentifier(tableName)}
            WHERE band_type = @bandType
              AND snapshot_date = @snapshotDate;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    private void ChangeOneNarrowBandHistoryRank(string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH selected AS (
                SELECT ctid
                FROM band_team_rank_history_points
                WHERE band_type = @bandType
                  AND snapshot_date = @snapshotDate
                ORDER BY ranking_scope, combo_id, team_key
                LIMIT 1
            )
            UPDATE band_team_rank_history_points target
            SET adjusted_skill_rank = adjusted_skill_rank + 1000
            FROM selected
            WHERE target.ctid = selected.ctid;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    private void ChangeOneV2BandHistoryRank(string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH selected AS (
                SELECT ctid
                FROM band_team_rank_history_points_v2
                WHERE band_type = @bandType
                  AND snapshot_date = @snapshotDate
                ORDER BY ranking_scope, combo_id, team_key
                LIMIT 1
            )
            UPDATE band_team_rank_history_points_v2 target
            SET adjusted_skill_rank = adjusted_skill_rank + 1000
            FROM selected
            WHERE target.ctid = selected.ctid;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    private void StaleOneV2LatestRow(string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH selected AS (
                SELECT ctid
                FROM band_team_rank_history_latest_v2
                WHERE band_type = @bandType
                  AND snapshot_date = @snapshotDate
                ORDER BY ranking_scope, combo_id, team_key
                LIMIT 1
            )
            UPDATE band_team_rank_history_latest_v2 target
            SET snapshot_date = @staleDate
            FROM selected
            WHERE target.ctid = selected.ctid;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.Parameters.AddWithValue("staleDate", snapshotDate.AddDays(-1));
        cmd.ExecuteNonQuery();
    }

    private void SetV2LatestSnapshotDate(string bandType, string teamKey, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE band_team_rank_history_latest_v2
            SET snapshot_date = @snapshotDate
            WHERE band_type = @bandType
              AND team_key = @teamKey;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("teamKey", teamKey);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    private IReadOnlyList<DateOnly> GetV2LatestSnapshotDates(string bandType, string teamKey)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT snapshot_date
            FROM band_team_rank_history_latest_v2
            WHERE band_type = @bandType
              AND team_key = @teamKey
            ORDER BY ranking_scope, combo_id;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("teamKey", teamKey);
        using var reader = cmd.ExecuteReader();
        var dates = new List<DateOnly>();
        while (reader.Read())
            dates.Add(reader.GetFieldValue<DateOnly>(0));
        return dates;
    }

    private void SeedCompactV3Duets()
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE band_rank_history_compact_v3_state (
                band_type TEXT PRIMARY KEY,
                status TEXT NOT NULL,
                max_snapshot_date DATE
            );
            CREATE TABLE band_rank_history_team_v3_duets (
                team_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                team_key TEXT NOT NULL UNIQUE
            );
            CREATE TABLE band_rank_history_combo_v3_duets (
                combo_ref INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                combo_id TEXT NOT NULL UNIQUE
            );
            CREATE TABLE band_team_rank_history_points_v3_duets (
                team_id BIGINT NOT NULL,
                scope_id SMALLINT NOT NULL,
                combo_ref INT NOT NULL,
                snapshot_date DATE NOT NULL,
                snapshot_id BIGINT NOT NULL,
                generation_id BIGINT NOT NULL,
                snapshot_taken_at TIMESTAMPTZ NOT NULL,
                row_fingerprint BYTEA NOT NULL,
                adjusted_skill_rank INT NOT NULL,
                weighted_rank INT NOT NULL,
                fc_rate_rank INT NOT NULL,
                total_score_rank INT NOT NULL,
                adjusted_skill_rating DOUBLE PRECISION,
                weighted_rating DOUBLE PRECISION,
                fc_rate DOUBLE PRECISION,
                total_score BIGINT,
                songs_played INT,
                coverage DOUBLE PRECISION,
                full_combo_count INT,
                total_charted_songs INT,
                total_ranked_teams INT,
                raw_weighted_rating DOUBLE PRECISION,
                raw_skill_rating DOUBLE PRECISION,
                PRIMARY KEY (team_id, scope_id, combo_ref, snapshot_date)
            );

            INSERT INTO band_rank_history_team_v3_duets (team_key)
            SELECT DISTINCT team_key
            FROM band_team_rank_history_points_v2
            WHERE band_type = 'Band_Duets';

            INSERT INTO band_rank_history_combo_v3_duets (combo_id)
            SELECT DISTINCT combo_id
            FROM band_team_rank_history_points_v2
            WHERE band_type = 'Band_Duets'
              AND combo_id <> '';

            INSERT INTO band_team_rank_history_points_v3_duets (
                team_id, scope_id, combo_ref, snapshot_date, snapshot_id, generation_id,
                snapshot_taken_at, row_fingerprint, adjusted_skill_rank, weighted_rank,
                fc_rate_rank, total_score_rank, adjusted_skill_rating, weighted_rating,
                fc_rate, total_score, songs_played, coverage, full_combo_count,
                total_charted_songs, total_ranked_teams, raw_weighted_rating, raw_skill_rating)
            SELECT
                team.team_id,
                CASE points.ranking_scope WHEN 'overall' THEN 0::smallint ELSE 1::smallint END,
                COALESCE(combo.combo_ref, 0),
                points.snapshot_date,
                points.snapshot_id,
                points.generation_id,
                points.snapshot_taken_at,
                decode(points.row_fingerprint, 'hex'),
                points.adjusted_skill_rank,
                points.weighted_rank,
                points.fc_rate_rank,
                points.total_score_rank,
                points.adjusted_skill_rating,
                points.weighted_rating,
                points.fc_rate,
                points.total_score,
                points.songs_played,
                points.coverage,
                points.full_combo_count,
                points.total_charted_songs,
                points.total_ranked_teams,
                points.raw_weighted_rating,
                points.raw_skill_rating
            FROM band_team_rank_history_points_v2 points
            JOIN band_rank_history_team_v3_duets team USING (team_key)
            LEFT JOIN band_rank_history_combo_v3_duets combo
              ON combo.combo_id = points.combo_id
             AND points.combo_id <> ''
            WHERE points.band_type = 'Band_Duets';

            INSERT INTO band_rank_history_compact_v3_state (band_type, status, max_snapshot_date)
            SELECT 'Band_Duets', 'ready', max(snapshot_date)
            FROM band_team_rank_history_points_v3_duets;
            """;
        cmd.ExecuteNonQuery();
    }

    private void SeedCompactV3Trios()
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE band_rank_history_compact_v3_state (
                band_type TEXT PRIMARY KEY,
                status TEXT NOT NULL,
                max_snapshot_date DATE
            );
            CREATE TABLE band_rank_history_team_v3_trios (
                team_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                team_key TEXT NOT NULL UNIQUE
            );
            CREATE TABLE band_rank_history_combo_v3_trios (
                combo_ref INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                combo_id TEXT NOT NULL UNIQUE
            );
            CREATE TABLE band_team_rank_history_points_v3_trios (
                team_id BIGINT NOT NULL,
                scope_id SMALLINT NOT NULL,
                combo_ref INT NOT NULL,
                snapshot_date DATE NOT NULL,
                snapshot_id BIGINT NOT NULL,
                generation_id BIGINT NOT NULL,
                snapshot_taken_at TIMESTAMPTZ NOT NULL,
                row_fingerprint BYTEA NOT NULL,
                adjusted_skill_rank INT NOT NULL,
                weighted_rank INT NOT NULL,
                fc_rate_rank INT NOT NULL,
                total_score_rank INT NOT NULL,
                adjusted_skill_rating DOUBLE PRECISION,
                weighted_rating DOUBLE PRECISION,
                fc_rate DOUBLE PRECISION,
                total_score BIGINT,
                songs_played INT,
                coverage DOUBLE PRECISION,
                full_combo_count INT,
                total_charted_songs INT,
                total_ranked_teams INT,
                raw_weighted_rating DOUBLE PRECISION,
                raw_skill_rating DOUBLE PRECISION,
                PRIMARY KEY (team_id, scope_id, combo_ref, snapshot_date)
            );

            INSERT INTO band_rank_history_team_v3_trios (team_key)
            SELECT DISTINCT team_key
            FROM band_team_rank_history_points_v2
            WHERE band_type = 'Band_Trios';

            INSERT INTO band_rank_history_combo_v3_trios (combo_id)
            SELECT DISTINCT combo_id
            FROM band_team_rank_history_points_v2
            WHERE band_type = 'Band_Trios'
              AND combo_id <> '';

            INSERT INTO band_team_rank_history_points_v3_trios (
                team_id, scope_id, combo_ref, snapshot_date, snapshot_id, generation_id,
                snapshot_taken_at, row_fingerprint, adjusted_skill_rank, weighted_rank,
                fc_rate_rank, total_score_rank, adjusted_skill_rating, weighted_rating,
                fc_rate, total_score, songs_played, coverage, full_combo_count,
                total_charted_songs, total_ranked_teams, raw_weighted_rating, raw_skill_rating)
            SELECT
                team.team_id,
                CASE points.ranking_scope WHEN 'overall' THEN 0::smallint ELSE 1::smallint END,
                COALESCE(combo.combo_ref, 0),
                points.snapshot_date,
                points.snapshot_id,
                points.generation_id,
                points.snapshot_taken_at,
                decode(points.row_fingerprint, 'hex'),
                points.adjusted_skill_rank,
                points.weighted_rank,
                points.fc_rate_rank,
                points.total_score_rank,
                points.adjusted_skill_rating,
                points.weighted_rating,
                points.fc_rate,
                points.total_score,
                points.songs_played,
                points.coverage,
                points.full_combo_count,
                points.total_charted_songs,
                points.total_ranked_teams,
                points.raw_weighted_rating,
                points.raw_skill_rating
            FROM band_team_rank_history_points_v2 points
            JOIN band_rank_history_team_v3_trios team USING (team_key)
            LEFT JOIN band_rank_history_combo_v3_trios combo
              ON combo.combo_id = points.combo_id
             AND points.combo_id <> ''
            WHERE points.band_type = 'Band_Trios';

            INSERT INTO band_rank_history_compact_v3_state (band_type, status, max_snapshot_date)
            SELECT 'Band_Trios', 'ready', max(snapshot_date)
            FROM band_team_rank_history_points_v3_trios;
            """;
        cmd.ExecuteNonQuery();
    }

    private void SeedCompactV3Quad()
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE band_rank_history_compact_v3_state (
                band_type TEXT PRIMARY KEY,
                status TEXT NOT NULL,
                max_snapshot_date DATE
            );
            CREATE TABLE band_rank_history_team_v3_quad (
                team_id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                team_key TEXT NOT NULL UNIQUE
            );
            CREATE TABLE band_rank_history_combo_v3_quad (
                combo_ref INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                combo_id TEXT NOT NULL UNIQUE
            );
            CREATE TABLE band_team_rank_history_points_v3_quad (
                team_id BIGINT NOT NULL,
                scope_id SMALLINT NOT NULL,
                combo_ref INT NOT NULL,
                snapshot_date DATE NOT NULL,
                snapshot_id BIGINT NOT NULL,
                generation_id BIGINT NOT NULL,
                snapshot_taken_at TIMESTAMPTZ NOT NULL,
                row_fingerprint BYTEA NOT NULL,
                adjusted_skill_rank INT NOT NULL,
                weighted_rank INT NOT NULL,
                fc_rate_rank INT NOT NULL,
                total_score_rank INT NOT NULL,
                adjusted_skill_rating DOUBLE PRECISION,
                weighted_rating DOUBLE PRECISION,
                fc_rate DOUBLE PRECISION,
                total_score BIGINT,
                songs_played INT,
                coverage DOUBLE PRECISION,
                full_combo_count INT,
                total_charted_songs INT,
                total_ranked_teams INT,
                raw_weighted_rating DOUBLE PRECISION,
                raw_skill_rating DOUBLE PRECISION,
                PRIMARY KEY (team_id, scope_id, combo_ref, snapshot_date)
            );

            INSERT INTO band_rank_history_team_v3_quad (team_key)
            SELECT DISTINCT team_key
            FROM band_team_rank_history_points_v2
            WHERE band_type = 'Band_Quad';

            INSERT INTO band_rank_history_combo_v3_quad (combo_id)
            SELECT DISTINCT combo_id
            FROM band_team_rank_history_points_v2
            WHERE band_type = 'Band_Quad'
              AND combo_id <> '';

            INSERT INTO band_team_rank_history_points_v3_quad (
                team_id, scope_id, combo_ref, snapshot_date, snapshot_id, generation_id,
                snapshot_taken_at, row_fingerprint, adjusted_skill_rank, weighted_rank,
                fc_rate_rank, total_score_rank, adjusted_skill_rating, weighted_rating,
                fc_rate, total_score, songs_played, coverage, full_combo_count,
                total_charted_songs, total_ranked_teams, raw_weighted_rating, raw_skill_rating)
            SELECT
                team.team_id,
                CASE points.ranking_scope WHEN 'overall' THEN 0::smallint ELSE 1::smallint END,
                COALESCE(combo.combo_ref, 0),
                points.snapshot_date,
                points.snapshot_id,
                points.generation_id,
                points.snapshot_taken_at,
                decode(points.row_fingerprint, 'hex'),
                points.adjusted_skill_rank,
                points.weighted_rank,
                points.fc_rate_rank,
                points.total_score_rank,
                points.adjusted_skill_rating,
                points.weighted_rating,
                points.fc_rate,
                points.total_score,
                points.songs_played,
                points.coverage,
                points.full_combo_count,
                points.total_charted_songs,
                points.total_ranked_teams,
                points.raw_weighted_rating,
                points.raw_skill_rating
            FROM band_team_rank_history_points_v2 points
            JOIN band_rank_history_team_v3_quad team USING (team_key)
            LEFT JOIN band_rank_history_combo_v3_quad combo
              ON combo.combo_id = points.combo_id
             AND points.combo_id <> ''
            WHERE points.band_type = 'Band_Quad';

            INSERT INTO band_rank_history_compact_v3_state (band_type, status, max_snapshot_date)
            SELECT 'Band_Quad', 'ready', max(snapshot_date)
            FROM band_team_rank_history_points_v3_quad;
            """;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void CompactDaily_WritesPublishedRankingsAsOneDailyPartitionThatMatchesV2History()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        Db.SnapshotBandRankHistoryChunked("Band_Duets", new BandRankHistorySnapshotOptions
        {
            WriteMode = BandRankHistoryWriteMode.V2Only,
            UseLatestState = false,
        });
        using var v2Db = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly);
        var comboId = BandComboIds.FromEpicRawCombo("0:1");
        var expectedOverall = v2Db.GetBandRankHistory("Band_Duets", "p1:p2");
        var expectedCombo = v2Db.GetBandRankHistory("Band_Duets", "p1:p2", comboId);
        Assert.NotEmpty(expectedOverall);
        Assert.NotEmpty(expectedCombo);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using var compactDb = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly, mode: BandRankHistoryMode.CompactDaily);
        var first = compactDb.WriteBandRankHistoryCompactDaily("Band_Duets", scrapeId: 41, today);
        var second = compactDb.WriteBandRankHistoryCompactDaily("Band_Duets", scrapeId: 42, today);

        Assert.True(first.Written);
        Assert.Equal(CountRows("band_team_rankings_current_band_duets"), first.Rows);
        Assert.Equal(3, first.NewTeams);
        Assert.False(second.Written);
        Assert.Equal("already written", second.Reason);
        Assert.Equal(
            [$"band_team_rank_history_points_v3_duets_d{today:yyyyMMdd}"],
            CompactPartitions("band_team_rank_history_points_v3_duets"));

        // The compact reader serves exactly what the v2 writer would have stored.
        Assert.Equal(JsonSerializer.Serialize(expectedOverall), JsonSerializer.Serialize(compactDb.GetBandRankHistory("Band_Duets", "p1:p2")));
        Assert.Equal(JsonSerializer.Serialize(expectedCombo), JsonSerializer.Serialize(compactDb.GetBandRankHistory("Band_Duets", "p1:p2", comboId)));

        // Old background-job rows do not make compact daily history report catch-up work.
        compactDb.EnqueueBandRankHistoryJob(41, "Band_Duets", today, BandRankHistoryMode.Background.ToString());
        var status = compactDb.GetBandRankHistoryStatus("Band_Duets");
        Assert.Equal("current", status.HistoryStatus);
        Assert.Equal(today.ToString("yyyy-MM-dd"), status.HistoryComputedThrough);
        Assert.Null(status.HistoryMessage);

        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT (SELECT count(*) FROM pg_constraint WHERE conname LIKE '%_d{today:yyyyMMdd}_bound'),
                   (SELECT array_to_string(reloptions, ',') FROM pg_class WHERE relname = 'band_team_rank_history_points_v3_duets_d{today:yyyyMMdd}'),
                   (SELECT count(*) FROM band_team_rank_history_points_v3_duets WHERE snapshot_id = 41 AND octet_length(row_fingerprint) = 16)
            """;
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.DoesNotContain("autovacuum_enabled", reader.IsDBNull(1) ? "" : reader.GetString(1));
        Assert.Equal(first.Rows, reader.GetInt64(2));
    }

    [Fact]
    public void CompactDaily_RebuildsAnInterruptedPartitionAndAddsNewTeamsLater()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);
        using var compactDb = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly, mode: BandRankHistoryMode.CompactDaily);
        compactDb.WriteBandRankHistoryCompactDaily("Band_Duets", scrapeId: 1, yesterday);

        // An interrupted build leaves an unattached table with today's name behind.
        ExecuteSql($"""
            CREATE TABLE band_team_rank_history_points_v3_duets_d{today:yyyyMMdd}
                (LIKE band_team_rank_history_points_v3_duets INCLUDING DEFAULTS INCLUDING CONSTRAINTS);
            """);
        var persistence = new BandLeaderboardPersistence(_fixture.DataSource, Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());
        persistence.UpsertBandEntries("song_1", "Band_Duets", [MakeBandEntry(["p7", "p8"], "0:1", 700)]);
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);

        var result = compactDb.WriteBandRankHistoryCompactDaily("Band_Duets", scrapeId: 2, today);

        Assert.True(result.Written);
        Assert.Equal(1, result.NewTeams);
        Assert.Equal(2, CompactPartitions("band_team_rank_history_points_v3_duets").Count);
        var history = compactDb.GetBandRankHistory("Band_Duets", "p1:p2");
        Assert.Equal([yesterday, today], history.Select(h => DateOnly.Parse(h.SnapshotDate, CultureInfo.InvariantCulture)).ToArray());
        Assert.Single(compactDb.GetBandRankHistory("Band_Duets", "p7:p8"));
    }

    [Fact]
    public void CompactDaily_RetentionDropsOnlyPartitionsWhollyBeforeTheWindow()
    {
        SeedBandRankingsSource();
        Db.RebuildBandTeamRankings("Band_Duets", totalChartedSongs: 2);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        using var compactDb = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly, mode: BandRankHistoryMode.CompactDaily);
        foreach (var daysAgo in new[] { 40, 31, 30, 0 })
            compactDb.WriteBandRankHistoryCompactDaily("Band_Duets", scrapeId: 100 - daysAgo, today.AddDays(-daysAgo));
        // A frozen monthly partition from the earlier compaction.
        var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-4);
        ExecuteSql($"""
            CREATE TABLE band_team_rank_history_points_v3_duets_{month:yyyyMM}
                PARTITION OF band_team_rank_history_points_v3_duets
                FOR VALUES FROM ('{month:yyyy-MM-dd}') TO ('{month.AddMonths(1):yyyy-MM-dd}');
            """);

        var retention = compactDb.DropExpiredBandRankHistoryPartitions("Band_Duets", today, retentionDays: 30);
        var again = compactDb.DropExpiredBandRankHistoryPartitions("Band_Duets", today, retentionDays: 30);

        Assert.Equal(today.AddDays(-30), retention.Cutoff);
        Assert.Equal(
            new[]
            {
                $"band_team_rank_history_points_v3_duets_{month:yyyyMM}",
                $"band_team_rank_history_points_v3_duets_d{today.AddDays(-40):yyyyMMdd}",
                $"band_team_rank_history_points_v3_duets_d{today.AddDays(-31):yyyyMMdd}",
            }.Order(StringComparer.Ordinal),
            retention.DroppedPartitions.Order(StringComparer.Ordinal));
        Assert.Empty(again.DroppedPartitions);
        Assert.Equal(
            [$"band_team_rank_history_points_v3_duets_d{today.AddDays(-30):yyyyMMdd}", $"band_team_rank_history_points_v3_duets_d{today:yyyyMMdd}"],
            CompactPartitions("band_team_rank_history_points_v3_duets"));
        var dates = compactDb.GetBandRankHistory("Band_Duets", "p1:p2", days: 30)
            .Select(h => DateOnly.Parse(h.SnapshotDate, CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal([today.AddDays(-30), today], dates);

        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT min_snapshot_date, max_snapshot_date FROM band_rank_history_compact_v3_state WHERE band_type = 'Band_Duets'";
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(today.AddDays(-30), reader.GetFieldValue<DateOnly>(0));
        Assert.Equal(today, reader.GetFieldValue<DateOnly>(1));
    }

    [Fact]
    public void CompactDaily_WithoutBandRankingsWritesNothing()
    {
        using var compactDb = CreateMetaDatabase(BandRankHistoryApiReadSource.V2NarrowOnly, mode: BandRankHistoryMode.CompactDaily);

        var result = compactDb.WriteBandRankHistoryCompactDaily("Band_Quad", scrapeId: 1, DateOnly.FromDateTime(DateTime.UtcNow));

        Assert.False(result.Written);
        Assert.Equal("no band rankings to record", result.Reason);
        Assert.Empty(CompactPartitions("band_team_rank_history_points_v3_quad"));
    }

    private List<string> CompactPartitions(string parent)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid
            WHERE i.inhparent = to_regclass(@parent) ORDER BY c.relname
            """;
        cmd.Parameters.AddWithValue("parent", $"public.{parent}");
        using var reader = cmd.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
            names.Add(reader.GetString(0));
        return names;
    }

    private long CountRows(string table)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM {table}";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void ExecuteSql(string sql)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private MetaDatabase CreateMetaDatabase(
        BandRankHistoryApiReadSource apiReadSource,
        bool compactV3DuetsReadEnabled = false,
        bool compactV3TriosReadEnabled = false,
        bool compactV3QuadReadEnabled = false,
        BandRankHistoryMode mode = BandRankHistoryMode.Inline) => new(
        _fixture.DataSource,
        Substitute.For<Microsoft.Extensions.Logging.ILogger<MetaDatabase>>(),
        new BandRankHistoryOptions
        {
            Mode = mode,
            ApiReadSource = apiReadSource,
            CompactV3DuetsReadEnabled = compactV3DuetsReadEnabled,
            CompactV3TriosReadEnabled = compactV3TriosReadEnabled,
            CompactV3QuadReadEnabled = compactV3QuadReadEnabled,
        });

    private sealed record BandRankingMetadataCounts(
        int RowCount,
        int RowsWithGeneration,
        int RowsWithFingerprint,
        int DistinctGenerationCount,
        long GenerationId);

    private int CountCompositeRankHistoryRows(string accountId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM composite_rank_history WHERE account_id = @accountId";
        cmd.Parameters.AddWithValue("accountId", accountId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private DateOnly[] GetCompositeRankHistoryDates(string accountId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT snapshot_date FROM composite_rank_history WHERE account_id = @accountId ORDER BY snapshot_date";
        cmd.Parameters.AddWithValue("accountId", accountId);
        using var reader = cmd.ExecuteReader();
        var dates = new List<DateOnly>();
        while (reader.Read())
            dates.Add(reader.GetFieldValue<DateOnly>(0));
        return dates.ToArray();
    }

    private void InsertCompositeRankHistoryRow(string accountId, DateOnly snapshotDate, int rank)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO composite_rank_history (
                account_id,
                snapshot_date,
                composite_rank,
                composite_rating,
                instruments_played,
                total_songs_played)
            VALUES (@accountId, @snapshotDate, @rank, @rating, 1, 1)";
        cmd.Parameters.AddWithValue("accountId", accountId);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.Parameters.AddWithValue("rank", rank);
        cmd.Parameters.AddWithValue("rating", 1.0f / Math.Max(1, rank));
        cmd.ExecuteNonQuery();
    }

    private void CloneBandHistorySnapshot(string bandType, DateOnly sourceDate, DateOnly targetDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO band_team_rank_history (
                band_type, ranking_scope, combo_id, team_key, team_members,
                songs_played, total_charted_songs, coverage, raw_skill_rating,
                adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank,
                fc_rate, fc_rate_rank, total_score, total_score_rank, avg_accuracy,
                full_combo_count, avg_stars, best_rank, avg_rank, raw_weighted_rating,
                computed_at, snapshot_date)
            SELECT
                band_type, ranking_scope, combo_id, team_key, team_members,
                songs_played, total_charted_songs, coverage, raw_skill_rating,
                adjusted_skill_rating, adjusted_skill_rank, weighted_rating, weighted_rank,
                fc_rate, fc_rate_rank, total_score, total_score_rank, avg_accuracy,
                full_combo_count, avg_stars, best_rank, avg_rank, raw_weighted_rating,
                computed_at, @targetDate
            FROM band_team_rank_history
            WHERE band_type = @bandType AND snapshot_date = @sourceDate
            ON CONFLICT DO NOTHING;

            INSERT INTO band_team_rank_history_points (
                band_type, ranking_scope, combo_id, team_key, snapshot_date,
                snapshot_taken_at, adjusted_skill_rank, weighted_rank, fc_rate_rank,
                total_score_rank, adjusted_skill_rating, weighted_rating, fc_rate,
                total_score, songs_played, coverage, full_combo_count,
                total_charted_songs, total_ranked_teams, raw_weighted_rating,
                raw_skill_rating)
            SELECT
                band_type, ranking_scope, combo_id, team_key, @targetDate,
                snapshot_taken_at, adjusted_skill_rank, weighted_rank, fc_rate_rank,
                total_score_rank, adjusted_skill_rating, weighted_rating, fc_rate,
                total_score, songs_played, coverage, full_combo_count,
                total_charted_songs, total_ranked_teams, raw_weighted_rating,
                raw_skill_rating
            FROM band_team_rank_history_points
            WHERE band_type = @bandType AND snapshot_date = @sourceDate
            ON CONFLICT DO NOTHING;

            INSERT INTO band_team_ranking_stats_history (
                band_type, ranking_scope, combo_id, total_teams, computed_at, snapshot_date)
            SELECT band_type, ranking_scope, combo_id, total_teams, computed_at, @targetDate
            FROM band_team_ranking_stats_history
            WHERE band_type = @bandType AND snapshot_date = @sourceDate
            ON CONFLICT DO NOTHING;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("sourceDate", sourceDate);
        cmd.Parameters.AddWithValue("targetDate", targetDate);
        cmd.ExecuteNonQuery();
    }

    private void DeleteBandEntries(string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM band_entries WHERE band_type = @bandType";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.ExecuteNonQuery();
    }

    private void DeleteBandEntriesForSong(string songId, string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM band_entries WHERE song_id = @songId AND band_type = @bandType";
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.ExecuteNonQuery();
    }

    private BandCurrentProjectionScopeResult RebuildCurrentBandProjectionScope(string songId, string bandType, string rankingScope, string scopeComboId, bool publishOnSuccess = true)
    {
        var builder = CreateBandCurrentProjectionBuilder();

        return builder.RebuildScopeAsync(
                new BandCurrentProjectionScopeKey(songId, bandType, rankingScope, scopeComboId),
                new BandCurrentProjectionRebuildOptions { PublishOnSuccess = publishOnSuccess })
            .GetAwaiter()
            .GetResult();
    }

    private BandCurrentProjectionBuilder CreateBandCurrentProjectionBuilder() =>
        new(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandCurrentProjectionBuilder>>());

    private void UpdateBandEntryScore(string songId, string bandType, string teamKey, int score)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE band_entries
            SET score = @score,
                last_updated_at = now()
            WHERE song_id = @songId
              AND band_type = @bandType
              AND team_key = @teamKey;
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("teamKey", teamKey);
        cmd.Parameters.AddWithValue("score", score);
        cmd.ExecuteNonQuery();
    }

    private long? GetCurrentBandProjectionPublishedGeneration(BandCurrentProjectionScopeKey scope)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT published_generation
            FROM band_current_projection_scope
            WHERE song_id = @songId
              AND band_type = @bandType
              AND ranking_scope = @rankingScope
              AND scope_combo_id = @scopeComboId;
            """;
        cmd.Parameters.AddWithValue("songId", scope.SongId);
        cmd.Parameters.AddWithValue("bandType", scope.BandType);
        cmd.Parameters.AddWithValue("rankingScope", scope.RankingScope);
        cmd.Parameters.AddWithValue("scopeComboId", scope.ScopeComboId);
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value);
    }

    private int CountCurrentBandProjectionRows(BandCurrentProjectionScopeKey scope, long generation)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*)
            FROM current_band_leaderboard_entries
            WHERE song_id = @songId
              AND band_type = @bandType
              AND ranking_scope = @rankingScope
              AND scope_combo_id = @scopeComboId
              AND projection_generation = @generation;
            """;
        cmd.Parameters.AddWithValue("songId", scope.SongId);
        cmd.Parameters.AddWithValue("bandType", scope.BandType);
        cmd.Parameters.AddWithValue("rankingScope", scope.RankingScope);
        cmd.Parameters.AddWithValue("scopeComboId", scope.ScopeComboId);
        cmd.Parameters.AddWithValue("generation", generation);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void SeedPruneScope(
        string bandType,
        string songId,
        long publishedGeneration,
        long projectionGeneration,
        bool prunePending,
        long rowCount = 1,
        long publishedRowCount = 1)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO band_current_projection_scope (
                song_id,
                band_type,
                ranking_scope,
                scope_combo_id,
                projection_generation,
                published_generation,
                row_count,
                published_row_count,
                prune_pending,
                status,
                last_rebuilt_at,
                updated_at)
            VALUES (
                @songId,
                @bandType,
                'overall',
                '',
                @projectionGeneration,
                @publishedGeneration,
                @rowCount,
                @publishedRowCount,
                @prunePending,
                'ready',
                now(),
                now());

            INSERT INTO current_band_leaderboard_entries (
                song_id,
                band_type,
                ranking_scope,
                scope_combo_id,
                team_key,
                team_members,
                score,
                first_seen_at,
                last_updated_at,
                projection_generation,
                computed_at)
            SELECT @songId,
                   @bandType,
                   'overall',
                   '',
                   'team-' || generation,
                   ARRAY['player-a', 'player-b'],
                   generation::INTEGER,
                   now(),
                   now(),
                   generation,
                   now()
            FROM (
                VALUES
                    (5::BIGINT),
                    (@publishedGeneration::BIGINT),
                    (@projectionGeneration::BIGINT)
            ) generations(generation);
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue(
            "publishedGeneration",
            publishedGeneration);
        cmd.Parameters.AddWithValue(
            "projectionGeneration",
            projectionGeneration);
        cmd.Parameters.AddWithValue("rowCount", rowCount);
        cmd.Parameters.AddWithValue(
            "publishedRowCount",
            publishedRowCount);
        cmd.Parameters.AddWithValue("prunePending", prunePending);
        cmd.ExecuteNonQuery();
    }

    private void ClearPublishedCurrentBandProjectionScopes(long stateGeneration)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE band_current_projection_scope
            SET published_generation = NULL,
                published_row_count = 0;

            UPDATE band_current_projection_state
            SET current_generation = @stateGeneration;
            """;
        cmd.Parameters.AddWithValue("stateGeneration", stateGeneration);
        cmd.ExecuteNonQuery();
    }

    private long GetCurrentBandProjectionStateGeneration()
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE((SELECT current_generation FROM band_current_projection_state WHERE id = TRUE), 0);";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void UpdateCurrentBandProjectionScopeStatus(string songId, string bandType, string rankingScope, string scopeComboId, string status)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE band_current_projection_scope
            SET status = @status,
                updated_at = now()
            WHERE song_id = @songId
              AND band_type = @bandType
              AND ranking_scope = @rankingScope
              AND scope_combo_id = @scopeComboId;
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("rankingScope", rankingScope);
        cmd.Parameters.AddWithValue("scopeComboId", scopeComboId);
        cmd.Parameters.AddWithValue("status", status);
        cmd.ExecuteNonQuery();
    }

    private void ForceCurrentBandProjectionTopTeam(string songId, string bandType, string rankingScope, string scopeComboId, string teamKey, int score)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE current_band_leaderboard_entries
            SET score = CASE WHEN team_key = @teamKey THEN @score ELSE score END,
                rank = CASE WHEN team_key = @teamKey THEN 1 ELSE rank + 1 END
            WHERE song_id = @songId
              AND band_type = @bandType
              AND ranking_scope = @rankingScope
              AND scope_combo_id = @scopeComboId;
            """;
        cmd.Parameters.AddWithValue("songId", songId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("rankingScope", rankingScope);
        cmd.Parameters.AddWithValue("scopeComboId", scopeComboId);
        cmd.Parameters.AddWithValue("teamKey", teamKey);
        cmd.Parameters.AddWithValue("score", score);
        cmd.ExecuteNonQuery();
    }

    private void SeedTriosBandRankingsSource()
    {
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());

        persistence.UpsertBandEntries("trio_song", "Band_Trios",
        [
            MakeBandEntry(["t1", "t2", "t3"], "0:1:3", 3000, isFullCombo: true),
            MakeBandEntry(["t4", "t5", "t6"], "3:1:0", 2500),
            MakeBandEntry(["t1", "t2", "t3"], "0:1:2", 1000),
        ]);
    }

    private void SeedDuplicateTriosBandRankingsSource()
    {
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());

        persistence.UpsertBandEntries("dup_trio_song", "Band_Trios",
        [
            MakeBandEntry(["d1", "d2", "d3"], "1:3:3", 3100, isFullCombo: true),
            MakeBandEntry(["d4", "d5", "d6"], "3:1:3", 2800),
        ]);
    }

    private void SeedQuadBandRankingsSource()
    {
        var persistence = new BandLeaderboardPersistence(
            _fixture.DataSource,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<BandLeaderboardPersistence>>());

        persistence.UpsertBandEntries("quad_song", "Band_Quad",
        [
            MakeBandEntry(["q1", "q2", "q3", "q4"], "0:1:3:2", 4000, isFullCombo: true),
            MakeBandEntry(["q5", "q6", "q7", "q8"], "0:1:3:2", 3500),
        ]);
    }

    private void BackdateBandHistory(string bandType, DateOnly snapshotDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE band_team_rank_history
            SET snapshot_date = @snapshotDate
            WHERE band_type = @bandType;

            UPDATE band_team_ranking_stats_history
            SET snapshot_date = @snapshotDate
            WHERE band_type = @bandType;";
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("snapshotDate", snapshotDate);
        cmd.ExecuteNonQuery();
    }

    private void SetBandHistoryFreshnessDates(string bandType, DateTime currentComputedAt, DateOnly historyDate)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            UPDATE {BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentStatsTable(bandType))}
            SET computed_at = @currentComputedAt
            WHERE band_type = @bandType;

            UPDATE band_team_rank_history
            SET snapshot_date = @historyDate
            WHERE band_type = @bandType;

            UPDATE band_team_ranking_stats_history
            SET snapshot_date = @historyDate
            WHERE band_type = @bandType;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("currentComputedAt", currentComputedAt);
        cmd.Parameters.AddWithValue("historyDate", historyDate);
        cmd.ExecuteNonQuery();
    }

    private string GetBandHistoryJobStatus(long jobId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status FROM band_rank_history_jobs WHERE job_id = @jobId";
        cmd.Parameters.AddWithValue("jobId", jobId);
        return (string)cmd.ExecuteScalar()!;
    }

    private BandHistoryJobStatusDetails GetBandHistoryJobStatusDetails(long jobId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, attempts, last_error, failed_at FROM band_rank_history_jobs WHERE job_id = @jobId";
        cmd.Parameters.AddWithValue("jobId", jobId);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new BandHistoryJobStatusDetails(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetDateTime(3));
    }

    private int CountBandHistoryChunks(long jobId, string status)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM band_rank_history_job_chunks WHERE job_id = @jobId AND status = @status";
        cmd.Parameters.AddWithValue("jobId", jobId);
        cmd.Parameters.AddWithValue("status", status);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private BandHistoryChunkStatusCounts GetBandHistoryChunkStatusCounts(long jobId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FILTER (WHERE status = 'complete')::int,
                   COUNT(*) FILTER (WHERE status = 'failed')::int,
                   COUNT(*) FILTER (WHERE status = 'queued')::int,
                   COUNT(*) FILTER (WHERE status = 'running')::int
            FROM band_rank_history_job_chunks
            WHERE job_id = @jobId;
            """;
        cmd.Parameters.AddWithValue("jobId", jobId);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new BandHistoryChunkStatusCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3));
    }

    private List<BandHistoryChunkRange> GetBandHistoryChunkRanges(long jobId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ranking_scope, combo_id, chunk_ordinal, team_key_start, team_key_end,
                   estimated_rows, source_generation, status
            FROM band_rank_history_job_chunks
            WHERE job_id = @jobId
            ORDER BY ranking_scope, combo_id, chunk_ordinal;
            """;
        cmd.Parameters.AddWithValue("jobId", jobId);
        var chunks = new List<BandHistoryChunkRange>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            chunks.Add(new BandHistoryChunkRange(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5),
                reader.GetInt64(6),
                reader.GetString(7)));
        }

        return chunks;
    }

    private BandHistoryChunkCoverage GetBandHistoryChunkCoverage(long jobId, string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            WITH matched AS (
                SELECT src.ranking_scope, src.combo_id, src.team_key, COUNT(chunk.job_id)::int AS chunk_matches
                FROM {BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentRankingTable(bandType))} src
                LEFT JOIN band_rank_history_job_chunks chunk
                  ON chunk.job_id = @jobId
                 AND chunk.ranking_scope = src.ranking_scope
                 AND chunk.combo_id = src.combo_id
                 AND (chunk.team_key_start IS NULL OR src.team_key >= chunk.team_key_start)
                 AND (chunk.team_key_end IS NULL OR src.team_key <= chunk.team_key_end)
                WHERE src.band_type = @bandType
                GROUP BY src.ranking_scope, src.combo_id, src.team_key
            )
            SELECT COUNT(*) FILTER (WHERE chunk_matches = 1)::int,
                   COUNT(*) FILTER (WHERE chunk_matches <> 1)::int
            FROM matched;
            """;
        cmd.Parameters.AddWithValue("jobId", jobId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new BandHistoryChunkCoverage(reader.GetInt32(0), reader.GetInt32(1));
    }

    private void InsertLegacyStyleBandHistoryChunks(long jobId, string bandType)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO band_rank_history_job_chunks (job_id, band_type, ranking_scope, combo_id, status, updated_at)
            SELECT @jobId, band_type, ranking_scope, combo_id, 'queued', now()
            FROM {BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentStatsTable(bandType))}
            WHERE band_type = @bandType;
            """;
        cmd.Parameters.AddWithValue("jobId", jobId);
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.ExecuteNonQuery();
    }

    private void FailOneBandHistoryChunk(long jobId)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH selected AS (
                SELECT ctid
                FROM band_rank_history_job_chunks
                WHERE job_id = @jobId AND status = 'complete'
                ORDER BY ranking_scope, combo_id
                LIMIT 1
            )
            UPDATE band_rank_history_job_chunks chunk
            SET status = 'failed',
                completed_at = NULL,
                last_error = 'test retry',
                updated_at = now()
            FROM selected
            WHERE chunk.ctid = selected.ctid;

            UPDATE band_rank_history_jobs job
            SET status = 'failed',
                failed_at = now(),
                completed_at = NULL,
                last_error = 'test retry',
                chunks_completed = counts.completed_count,
                updated_at = now()
            FROM (
                SELECT COUNT(*) FILTER (WHERE status = 'complete')::int AS completed_count
                FROM band_rank_history_job_chunks
                WHERE job_id = @jobId
            ) counts
            WHERE job.job_id = @jobId;
            """;
        cmd.Parameters.AddWithValue("jobId", jobId);
        cmd.ExecuteNonQuery();
    }

    private sealed record BandHistoryJobStatusDetails(string Status, int Attempts, string? LastError, DateTime? FailedAt);

    private sealed record BandHistoryChunkStatusCounts(int Complete, int Failed, int Queued, int Running);

    private sealed record BandHistoryChunkRange(
        string RankingScope,
        string ComboId,
        int ChunkOrdinal,
        string? TeamKeyStart,
        string? TeamKeyEnd,
        long EstimatedRows,
        long SourceGeneration,
        string Status);

    private sealed record BandHistoryChunkCoverage(int CoveredRows, int RowsWithWrongMatchCount);

    private void SeedBandSearchProjection(string bandType, string teamKey, string[] memberAccountIds, string memberInstrumentsJson)
    {
        using var conn = _fixture.DataSource.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO band_search_team_projection (
                band_type, team_key, band_id, appearance_count, member_account_ids,
                member_instruments_json, combo_appearances_json, updated_at)
            VALUES (@bandType, @teamKey, @bandId, 1, @memberAccountIds,
                CAST(@memberInstrumentsJson AS jsonb), '{}'::jsonb, @updatedAt)
            ON CONFLICT (band_type, team_key) DO UPDATE SET
                member_account_ids = EXCLUDED.member_account_ids,
                member_instruments_json = EXCLUDED.member_instruments_json,
                updated_at = EXCLUDED.updated_at;
            """;
        cmd.Parameters.AddWithValue("bandType", bandType);
        cmd.Parameters.AddWithValue("teamKey", teamKey);
        cmd.Parameters.AddWithValue("bandId", BandIdentity.CreateBandId(bandType, teamKey));
        cmd.Parameters.AddWithValue("memberAccountIds", memberAccountIds);
        cmd.Parameters.AddWithValue("memberInstrumentsJson", memberInstrumentsJson);
        cmd.Parameters.AddWithValue("updatedAt", DateTime.UtcNow);
        cmd.ExecuteNonQuery();
    }

    private static string SerializeBandTeamRanking(BandTeamRankingDto entry)
    {
        return string.Join("|",
        [
            entry.BandType,
            entry.ComboId ?? string.Empty,
            entry.TeamKey,
            string.Join(",", entry.TeamMembers),
            entry.SongsPlayed.ToString(CultureInfo.InvariantCulture),
            entry.TotalChartedSongs.ToString(CultureInfo.InvariantCulture),
            entry.Coverage.ToString("R", CultureInfo.InvariantCulture),
            entry.RawSkillRating.ToString("R", CultureInfo.InvariantCulture),
            entry.AdjustedSkillRating.ToString("R", CultureInfo.InvariantCulture),
            entry.AdjustedSkillRank.ToString(CultureInfo.InvariantCulture),
            entry.WeightedRating.ToString("R", CultureInfo.InvariantCulture),
            entry.WeightedRank.ToString(CultureInfo.InvariantCulture),
            entry.FcRate.ToString("R", CultureInfo.InvariantCulture),
            entry.FcRateRank.ToString(CultureInfo.InvariantCulture),
            entry.TotalScore.ToString(CultureInfo.InvariantCulture),
            entry.TotalScoreRank.ToString(CultureInfo.InvariantCulture),
            entry.AvgAccuracy.ToString("R", CultureInfo.InvariantCulture),
            entry.FullComboCount.ToString(CultureInfo.InvariantCulture),
            entry.AvgStars.ToString("R", CultureInfo.InvariantCulture),
            entry.BestRank.ToString(CultureInfo.InvariantCulture),
            entry.AvgRank.ToString("R", CultureInfo.InvariantCulture),
            entry.RawWeightedRating?.ToString("R", CultureInfo.InvariantCulture) ?? "null",
            entry.TotalRankedTeams.ToString(CultureInfo.InvariantCulture),
        ]);
    }

}
