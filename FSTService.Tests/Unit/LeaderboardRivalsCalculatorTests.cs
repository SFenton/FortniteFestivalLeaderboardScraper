using FortniteFestival.Core.Models;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Tests.Helpers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class LeaderboardRivalsCalculatorTests : IDisposable
{
    private readonly InMemoryMetaDatabase _metaFixture = new();
    private readonly string _dataDir;
    private readonly GlobalLeaderboardPersistence _persistence;
    private readonly LeaderboardRivalsCalculator _sut;

    public LeaderboardRivalsCalculatorTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), $"fst_lb_rivals_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataDir);

        _persistence = new GlobalLeaderboardPersistence(
            _metaFixture.Db, new NullLoggerFactory(),
            NullLogger<GlobalLeaderboardPersistence>.Instance,
            _metaFixture.DataSource,
            Options.Create(new FeatureOptions()));
        _persistence.Initialize();

        _sut = new LeaderboardRivalsCalculator(
            _persistence, _metaFixture.Db,
            Options.Create(new ScraperOptions { LeaderboardRivalRadius = 3 }),
            Substitute.For<ILogger<LeaderboardRivalsCalculator>>());
    }

    public void Dispose()
    {
        _metaFixture.Dispose();
        _persistence.Dispose();
        try { Directory.Delete(_dataDir, true); } catch { }
    }

    private static void SeedScoresAndRankings(IInstrumentDatabase db,
        params (string SongId, (string AccountId, int Score)[] Entries)[] songs)
    {
        // 1) Insert leaderboard entries (so GetPlayerScores works)
        foreach (var (songId, entries) in songs)
        {
            db.UpsertEntries(songId, entries.Select(e => new LeaderboardEntry
            {
                AccountId = e.AccountId,
                Score = e.Score,
                Accuracy = 95,
                IsFullCombo = false,
                Stars = 5,
                Season = 3,
                Percentile = 99.0,
                EndTime = "2025-01-15T12:00:00Z",
            }).ToList());
        }

        // 2) RecomputeAllRanks sets per-song Rank values in LeaderboardEntries
        db.RecomputeAllRanks();

        // 3) ComputeSongStats populates entry counts/log weights needed by ranking CTE
        db.ComputeSongStats();

        // 4) ComputeAccountRankings populates the AccountRankings table
        db.ComputeAccountRankings(songs.Length);
    }

    private static void SeedCurrentProjection(IInstrumentDatabase db,
        params (string SongId, (string AccountId, int Score, int Rank)[] Entries)[] songs) =>
        SeedCurrentProjection(db, sourceSnapshotId: null, songs);

    private static void SeedCurrentProjection(
        IInstrumentDatabase db,
        long? sourceSnapshotId,
        params (string SongId, (string AccountId, int Score, int Rank)[] Entries)[] songs)
    {
        var pgDb = (InstrumentDatabase)db;
        var builder = new SoloCurrentProjectionBuilder(pgDb.DataSource, NullLogger<SoloCurrentProjectionBuilder>.Instance);
        builder.EnsureSchemaAsync().GetAwaiter().GetResult();

        using var conn = pgDb.DataSource.OpenConnection();
        foreach (var (songId, entries) in songs)
        {
            using (var scopeCmd = conn.CreateCommand())
            {
                scopeCmd.CommandText = """
                    INSERT INTO solo_current_projection_scope
                    (song_id, instrument, projection_generation, row_count, source_snapshot_id, status, error_message, last_rebuilt_at, updated_at)
                    VALUES (@songId, @instrument, 1, @rowCount, @sourceSnapshotId, 'ready', NULL, @now, @now)
                    ON CONFLICT (song_id, instrument) DO UPDATE SET
                        projection_generation = EXCLUDED.projection_generation,
                        row_count = EXCLUDED.row_count,
                        source_snapshot_id = EXCLUDED.source_snapshot_id,
                        status = EXCLUDED.status,
                        error_message = EXCLUDED.error_message,
                        last_rebuilt_at = EXCLUDED.last_rebuilt_at,
                        updated_at = EXCLUDED.updated_at
                    """;
                scopeCmd.Parameters.AddWithValue("songId", songId);
                scopeCmd.Parameters.AddWithValue("instrument", db.Instrument);
                scopeCmd.Parameters.AddWithValue("rowCount", entries.Length);
                scopeCmd.Parameters.AddWithValue(
                    "sourceSnapshotId",
                    NpgsqlTypes.NpgsqlDbType.Bigint,
                    sourceSnapshotId.HasValue ? sourceSnapshotId.Value : DBNull.Value);
                scopeCmd.Parameters.AddWithValue("now", DateTime.UtcNow);
                scopeCmd.ExecuteNonQuery();
            }

            foreach (var (accountId, score, rank) in entries)
            {
                using var entryCmd = conn.CreateCommand();
                entryCmd.CommandText = """
                    INSERT INTO current_leaderboard_entries
                    (song_id, instrument, account_id, score, accuracy, is_full_combo, stars, season, percentile, rank,
                     api_rank, source, difficulty, end_time, first_seen_at, last_updated_at, projection_generation, computed_at)
                    VALUES
                    (@songId, @instrument, @accountId, @score, 95, false, 5, 3, 99.0, @rank,
                     @rank, 'projection-test', 3, '2025-01-15T12:00:00Z', @now, @now, 1, @now)
                    ON CONFLICT (song_id, instrument, account_id) DO UPDATE SET
                        score = EXCLUDED.score,
                        rank = EXCLUDED.rank,
                        api_rank = EXCLUDED.api_rank,
                        source = EXCLUDED.source,
                        last_updated_at = EXCLUDED.last_updated_at
                    """;
                entryCmd.Parameters.AddWithValue("songId", songId);
                entryCmd.Parameters.AddWithValue("instrument", db.Instrument);
                entryCmd.Parameters.AddWithValue("accountId", accountId);
                entryCmd.Parameters.AddWithValue("score", score);
                entryCmd.Parameters.AddWithValue("rank", rank);
                entryCmd.Parameters.AddWithValue("now", DateTime.UtcNow);
                entryCmd.ExecuteNonQuery();
            }
        }
    }

    [Fact]
    public void ComputeForUser_ReturnsEmptyWhenUserHasNoScores()
    {
        var result = _sut.ComputeForUser("nonexistent");
        Assert.Equal(0, result.RivalCount);
        Assert.Equal(0, result.SampleCount);
    }

    [Fact]
    public void ComputeInstrument_ComputesLiveWithoutPersistingRows()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("above1", 1100), ("below1", 900)]),
            ("song2", [("user", 2000), ("above1", 2100), ("below1", 1900)]));

        var result = _sut.ComputeInstrument("user", "Solo_Guitar", "totalscore");

        Assert.True(result.UserFound);
        Assert.NotEmpty(result.Rivals);
        Assert.NotEmpty(result.Samples);
        Assert.Empty(_metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore"));
    }

    [Fact]
    public void ComputeInstrument_UsesCurrentStateScoresForNeighborSamples()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("neighbor", 1100)]),
            ("song2", [("user", 2000), ("neighbor", 2100)]));
        SeedCurrentProjection(db,
            ("song1", [("neighbor", 9100, 1), ("user", 1000, 2)]),
            ("song2", [("neighbor", 9200, 1), ("user", 2000, 2)]));

        var result = _sut.ComputeInstrument("user", "Solo_Guitar", "totalscore");
        var samples = result.Samples.Where(s => s.RivalAccountId == "neighbor").ToList();

        Assert.True(result.UserFound);
        Assert.NotEmpty(samples);
        Assert.Contains(samples, sample => sample.SongId == "song1" && sample.RivalScore == 9100);
        Assert.Contains(samples, sample => sample.SongId == "song2" && sample.RivalScore == 9200);
        Assert.DoesNotContain(samples, sample => sample.RivalScore is 1100 or 2100);
    }

    [Fact]
    public void ComputeForUser_FindsNeighborsAndBuildsRivals()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        // Seed 5 players across 3 songs
        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("above1", 1100), ("above2", 1200), ("below1", 900), ("below2", 800)]),
            ("song2", [("user", 2000), ("above1", 2100), ("below1", 1900)]),
            ("song3", [("user", 3000), ("above2", 3100)]));

        // Verify rankings were populated
        var ranking = db.GetAccountRanking("user");
        Assert.NotNull(ranking);
        var (above, self, below) = db.GetAccountRankingNeighborhood("user", radius: 3, rankBy: "totalscore");
        Assert.NotNull(self);

        var result = _sut.ComputeForUser("user");

        Assert.True(result.RivalCount > 0, "Should find at least one rival");
        Assert.True(result.SampleCount > 0, "Should have song samples");

        // Verify data was persisted
        var rivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore");
        Assert.NotEmpty(rivals);

        var aboveRivals = rivals.Where(r => r.Direction == "above").ToList();
        var belowRivals = rivals.Where(r => r.Direction == "below").ToList();

        // Should have above and/or below rivals
        Assert.True(aboveRivals.Count > 0 || belowRivals.Count > 0);
    }

    [Fact]
    public void ComputeForUser_ComputesAcrossMultipleRankMethods()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("neighbor1", 1100), ("neighbor2", 900)]),
            ("song2", [("user", 2000), ("neighbor1", 2100), ("neighbor2", 1900)]));

        var result = _sut.ComputeForUser("user");

        // Should compute for all 5 rank methods
        var rivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar");
        var methods = rivals.Select(r => r.RankMethod).Distinct().ToHashSet();

        // At least totalscore should be present
        Assert.Contains("totalscore", methods);
    }

    [Fact]
    public void MaintenanceBatch_MatchesPerUserAlgorithm_AndReadsProfilesOnce()
    {
        var db = _persistence.GetOrCreateInstrumentDb(
            "Solo_Guitar");
        var songs = Enumerable.Range(1, 205)
            .Select(index =>
                (
                    SongId: $"song-{index:D3}",
                    Entries: new[]
                    {
                        (
                            AccountId: "above-2",
                            Score: 1_500 + index),
                        (
                            AccountId: "above-1",
                            Score: 1_400 + index),
                        (
                            AccountId: "user-a",
                            Score: 1_300 + index),
                        (
                            AccountId: "user-b",
                            Score: 1_200 + index),
                        (
                            AccountId: "below-1",
                            Score: 1_100 + index),
                    }))
            .ToArray();
        SeedScoresAndRankings(db, songs);
        var users = new[]
        {
            "user-a",
            "user-b",
            "missing-user",
            "",
            "   ",
        };
        var expected = new Dictionary<
            string,
            LeaderboardInstrumentRivalsResult>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var userId in users.Where(
                     static userId =>
                         !string.IsNullOrWhiteSpace(userId)))
        {
            expected[userId] = _sut.ComputeInstrument(
                userId,
                "Solo_Guitar",
                LeaderboardRivalsCalculator.RankMethods);
        }

        var profileReads = 0;
        var requestedProfileAccounts = 0;
        _sut.ProfileBatchReadTestHook =
            (instrument, accountCount) =>
            {
                Assert.Equal("Solo_Guitar", instrument);
                profileReads++;
                requestedProfileAccounts = accountCount;
            };

        var batch = _sut.ComputeInstrumentBatch(
            users,
            "Solo_Guitar");

        Assert.Equal(1, profileReads);
        Assert.True(
            requestedProfileAccounts >= 5);
        Assert.Equal(3, batch.Results.Count);
        foreach (var (userId, expectedResult) in expected)
        {
            AssertInstrumentResultEquivalent(
                expectedResult,
                batch.Results[userId]);
        }
        Assert.All(
            batch.Results["user-a"].Samples
                .GroupBy(sample => (
                    sample.RankMethod,
                    sample.RivalAccountId)),
            samples => Assert.Equal(
                LeaderboardRivalsCalculator
                    .MaxSamplesPerRival,
                samples.Count()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void ScheduledBatch_PersistsEquivalentResults_AndReadsProfilesOncePerAccountBatch(int instrumentParallelism)
    {
        var db = _persistence.GetOrCreateInstrumentDb(
            "Solo_Guitar");
        var songs = Enumerable.Range(1, 20)
            .Select(index =>
                (
                    SongId: $"song-{index:D3}",
                    Entries: new[]
                    {
                        (AccountId: "above", Score: 1_500 + index),
                        (AccountId: "user-a", Score: 1_400 + index),
                        (AccountId: "user-b", Score: 1_300 + index),
                        (AccountId: "user-c", Score: 1_200 + index),
                        (AccountId: "below", Score: 1_100 + index),
                    }))
            .ToArray();
        SeedScoresAndRankings(db, songs);
        var users = new[]
        {
            "user-a",
            "user-b",
            "user-c",
        };
        var expected = users.ToDictionary(
            userId => userId,
            userId => _sut.ComputeInstrument(
                userId,
                "Solo_Guitar",
                LeaderboardRivalsCalculator.RankMethods),
            StringComparer.OrdinalIgnoreCase);
        var profileReads = 0;
        _sut.ProfileBatchReadTestHook =
            (_, _) => Interlocked.Increment(ref profileReads);
        var completedPairs = 0;
        var callbackCounts = new List<int>();

        var result = _sut.ComputeForUsersBatched(
            users,
            accountBatchSize: 2,
            rankingsAuthoritative: true,
            onPairComplete:
                (_, completed) =>
                {
                    completedPairs = completed;
                    callbackCounts.Add(completed);
                },
            instrumentParallelism: instrumentParallelism);

        var instrumentCount =
            _persistence.GetInstrumentKeys().Count;
        Assert.Equal(
            instrumentCount * 2,
            profileReads);
        Assert.Equal(
            instrumentCount * users.Length,
            completedPairs);
        Assert.Equal(
            Enumerable.Range(1, instrumentCount * users.Length),
            callbackCounts);
        Assert.Equal(
            expected.Values.Sum(item => item.Rivals.Count),
            result.RivalCount);
        Assert.Equal(
            expected.Values.Sum(item => item.Samples.Count),
            result.SampleCount);

        foreach (var (userId, expectedResult) in expected)
        {
            var persistedRivals = _metaFixture.Db
                .GetLeaderboardRivals(
                    userId,
                    "Solo_Guitar");
            Assert.Equal(
                expectedResult.Rivals
                    .Select(rival => (
                        rival.RivalAccountId,
                        rival.RankMethod,
                        rival.Direction,
                        rival.UserRank,
                        rival.RivalRank,
                        rival.SharedSongCount,
                        rival.AheadCount,
                        rival.BehindCount,
                        rival.AvgSignedDelta))
                    .OrderBy(row => row.RankMethod)
                    .ThenBy(row => row.Direction)
                    .ThenBy(row => row.RivalAccountId)
                    .ToArray(),
                persistedRivals
                    .Select(rival => (
                        rival.RivalAccountId,
                        rival.RankMethod,
                        rival.Direction,
                        rival.UserRank,
                        rival.RivalRank,
                        rival.SharedSongCount,
                        rival.AheadCount,
                        rival.BehindCount,
                        rival.AvgSignedDelta))
                    .OrderBy(row => row.RankMethod)
                    .ThenBy(row => row.Direction)
                    .ThenBy(row => row.RivalAccountId)
                    .ToArray());

            using var connection =
                _metaFixture.DataSource.OpenConnection();
            using var command =
                connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*)
                FROM leaderboard_rival_song_samples
                WHERE user_id = @userId
                  AND instrument = 'Solo_Guitar'
                """;
            command.Parameters.AddWithValue(
                "userId",
                userId);
            Assert.Equal(
                expectedResult.Samples.Count,
                Convert.ToInt32(
                    command.ExecuteScalar()));
        }
    }

    [Fact]
    public void ComputeForUser_PersistsSharedSongCountsCorrectly()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        // user and neighbor share 2 songs
        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("neighbor", 1100)]),
            ("song2", [("user", 2000), ("neighbor", 2100)]),
            // neighbor has a 3rd song user doesn't
            ("song3", [("neighbor", 3000)]));

        _sut.ComputeForUser("user");

        var rivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore");
        var neighborRival = rivals.FirstOrDefault(r => r.RivalAccountId == "neighbor");
        Assert.NotNull(neighborRival);
        Assert.Equal(2, neighborRival.SharedSongCount);
    }

    [Fact]
    public void ComputeForUser_PersistsSongSamples()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("neighbor", 1100)]),
            ("song2", [("user", 2000), ("neighbor", 1900)]));

        _sut.ComputeForUser("user");

        var samples = _metaFixture.Db.GetLeaderboardRivalSongSamples("user", "neighbor", "Solo_Guitar", "totalscore");
        Assert.NotEmpty(samples);

        // Should have samples for each shared song
        var songIds = samples.Select(s => s.SongId).ToHashSet();
        Assert.Contains("song1", songIds);
        Assert.Contains("song2", songIds);
    }

    [Fact]
    public void ComputeForUser_PreservesExistingRivalsWhenUserNotInAccountRankings()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        // Seed scores for "user" and a neighbor, compute rankings + rivals normally
        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("neighbor", 1100)]),
            ("song2", [("user", 2000), ("neighbor", 2100)]));

        _sut.ComputeForUser("user");
        var initialRivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore");
        Assert.NotEmpty(initialRivals);

        // Now clear AccountRankings (simulating a failed or empty ranking computation)
        var pgDb = (InstrumentDatabase)db;
        using (var conn = pgDb.DataSource.OpenConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM account_rankings WHERE instrument = 'Solo_Guitar';";
            cmd.ExecuteNonQuery();
        }

        // Compute again — user no longer in AccountRankings
        _sut.ComputeForUser("user");

        // Existing rivals should be PRESERVED (not wiped)
        var afterRivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore");
        Assert.NotEmpty(afterRivals);
        Assert.Equal(initialRivals.Count, afterRivals.Count);
    }

    [Fact]
    public void ComputeForUser_ReplacesWithEmptyWhenUserRankedButNoNeighbors()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");

        // Seed two users so we can compute rivals initially
        SeedScoresAndRankings(db,
            ("song1", [("user", 1000), ("neighbor", 1100)]),
            ("song2", [("user", 2000), ("neighbor", 2100)]));

        _sut.ComputeForUser("user");
        var initialRivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore");
        Assert.NotEmpty(initialRivals);

        // Remove the neighbor so user is ranked but alone (no neighbors in radius)
        var pgDb = (InstrumentDatabase)db;
        using (var conn = pgDb.DataSource.OpenConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM leaderboard_entries WHERE account_id = 'neighbor' AND instrument = 'Solo_Guitar';";
            cmd.ExecuteNonQuery();
        }

        // Recompute rankings with only the user
        db.RecomputeAllRanks();
        db.ComputeSongStats();
        db.ComputeAccountRankings(2);

        // Compute rivals — user IS ranked but has no neighbors
        _sut.ComputeForUser("user");

        // Rivals should be cleared (legitimate empty state)
        var afterRivals = _metaFixture.Db.GetLeaderboardRivals("user", "Solo_Guitar", "totalscore");
        Assert.Empty(afterRivals);
    }

    private static void AssertInstrumentResultEquivalent(
        LeaderboardInstrumentRivalsResult expected,
        LeaderboardInstrumentRivalsResult actual)
    {
        Assert.Equal(expected.Instrument, actual.Instrument);
        Assert.Equal(
            expected.HasUserScores,
            actual.HasUserScores);
        Assert.Equal(
            expected.CompletedRankMethods,
            actual.CompletedRankMethods);
        Assert.Equal(
            expected.UserRanks
                .OrderBy(pair => pair.Key)
                .ToArray(),
            actual.UserRanks
                .OrderBy(pair => pair.Key)
                .ToArray());
        Assert.Equal(
            expected.Rivals
                .Select(rival => (
                    rival.UserId,
                    rival.RivalAccountId,
                    rival.Instrument,
                    rival.RankMethod,
                    rival.Direction,
                    rival.UserRank,
                    rival.RivalRank,
                    rival.SharedSongCount,
                    rival.AheadCount,
                    rival.BehindCount,
                    rival.AvgSignedDelta))
                .OrderBy(row => row.RankMethod)
                .ThenBy(row => row.Direction)
                .ThenBy(row => row.RivalAccountId)
                .ToArray(),
            actual.Rivals
                .Select(rival => (
                    rival.UserId,
                    rival.RivalAccountId,
                    rival.Instrument,
                    rival.RankMethod,
                    rival.Direction,
                    rival.UserRank,
                    rival.RivalRank,
                    rival.SharedSongCount,
                    rival.AheadCount,
                    rival.BehindCount,
                    rival.AvgSignedDelta))
                .OrderBy(row => row.RankMethod)
                .ThenBy(row => row.Direction)
                .ThenBy(row => row.RivalAccountId)
                .ToArray());
        Assert.Equal(
            expected.Samples
                .Select(sample => (
                    sample.UserId,
                    sample.RivalAccountId,
                    sample.Instrument,
                    sample.RankMethod,
                    sample.SongId,
                    sample.UserRank,
                    sample.RivalRank,
                    sample.RankDelta,
                    sample.UserScore,
                    sample.RivalScore))
                .OrderBy(row => row.RankMethod)
                .ThenBy(row => row.RivalAccountId)
                .ThenBy(row => row.SongId)
                .ToArray(),
            actual.Samples
                .Select(sample => (
                    sample.UserId,
                    sample.RivalAccountId,
                    sample.Instrument,
                    sample.RankMethod,
                    sample.SongId,
                    sample.UserRank,
                    sample.RivalRank,
                    sample.RankDelta,
                    sample.UserScore,
                    sample.RivalScore))
                .OrderBy(row => row.RankMethod)
                .ThenBy(row => row.RivalAccountId)
                .ThenBy(row => row.SongId)
                .ToArray());
    }

    private void SeedPublishedCurrentProjection(
        IInstrumentDatabase db,
        params (string SongId, (string AccountId, int Score, int Rank)[] Entries)[] songs)
    {
        var publishedScrapeId = _metaFixture.Db.StartScrapeRun();
        _metaFixture.Db.CompleteScrapeRun(
            publishedScrapeId,
            songsScraped: songs.Length,
            totalEntries: songs.Sum(s => s.Entries.Length),
            totalRequests: songs.Length,
            totalBytes: 1024);

        SeedCurrentProjection(db, sourceSnapshotId: publishedScrapeId, songs);

        using var conn = _metaFixture.DataSource.OpenConnection();
        using (var pubCmd = conn.CreateCommand())
        {
            pubCmd.CommandText = """
                INSERT INTO scrape_publication_state (id, published_scrape_id, published_at, updated_at)
                VALUES (TRUE, @scrapeId, now(), now())
                ON CONFLICT (id) DO UPDATE SET
                    published_scrape_id = EXCLUDED.published_scrape_id,
                    published_at = EXCLUDED.published_at,
                    updated_at = EXCLUDED.updated_at
                """;
            pubCmd.Parameters.AddWithValue("scrapeId", (int)publishedScrapeId);
            pubCmd.ExecuteNonQuery();
        }

        foreach (var (songId, entries) in songs)
        {
            using var srcCmd = conn.CreateCommand();
            srcCmd.CommandText = """
                INSERT INTO leaderboard_published_scope_source (
                    published_scrape_id, song_id, instrument, scope_kind, source_kind,
                    source_snapshot_id, source_scrape_id, row_count, content_fingerprint,
                    coverage_fingerprint, reported_total_entries, reported_total_pages,
                    is_complete, created_at, validated_at)
                VALUES (
                    @publishedScrapeId, @songId, @instrument, 'alltime', 'snapshot',
                    @publishedScrapeId, @publishedScrapeId, @rowCount, md5(@songId),
                    md5(@songId || ':coverage'), @rowCount, 1,
                    TRUE, now(), now())
                ON CONFLICT (published_scrape_id, instrument, song_id, scope_kind) DO UPDATE SET
                    source_kind = EXCLUDED.source_kind,
                    source_snapshot_id = EXCLUDED.source_snapshot_id,
                    source_scrape_id = EXCLUDED.source_scrape_id,
                    row_count = EXCLUDED.row_count,
                    reported_total_entries = EXCLUDED.reported_total_entries,
                    reported_total_pages = EXCLUDED.reported_total_pages,
                    is_complete = EXCLUDED.is_complete,
                    validated_at = EXCLUDED.validated_at
                """;
            srcCmd.Parameters.AddWithValue("publishedScrapeId", (long)publishedScrapeId);
            srcCmd.Parameters.AddWithValue("songId", songId);
            srcCmd.Parameters.AddWithValue("instrument", db.Instrument);
            srcCmd.Parameters.AddWithValue("rowCount", (long)entries.Length);
            srcCmd.ExecuteNonQuery();
        }
    }

    [Fact]
    public void ComputeHeadToHeadFromPublished_ReturnsSharedSamplesAndGapsWithoutAccountRankings()
    {
        var db = _persistence.GetOrCreateInstrumentDb("Solo_Guitar");
        SeedPublishedCurrentProjection(
            db,
            ("song_shared_close", [("user_a", 9500, 10), ("rival_b", 9600, 9)]),
            ("song_shared_wide", [("user_a", 9900, 2), ("rival_b", 8100, 42)]),
            ("song_user_only", [("user_a", 9800, 5)]),
            ("song_rival_only", [("rival_b", 9700, 3)]));

        var result = _sut.ComputeHeadToHeadFromPublished(
            "user_a",
            "rival_b",
            "Solo_Guitar",
            "totalscore");

        Assert.Equal(2, result.Samples.Count);
        Assert.Equal("song_shared_close", result.Samples[0].SongId);
        Assert.Equal(-1, result.Samples[0].RankDelta);
        Assert.Equal(9500, result.Samples[0].UserScore);
        Assert.Equal(9600, result.Samples[0].RivalScore);
        Assert.Equal("song_shared_wide", result.Samples[1].SongId);
        Assert.Equal(40, result.Samples[1].RankDelta);

        var compete = Assert.Single(result.SongsToCompete);
        Assert.Equal("song_rival_only", compete.SongId);
        Assert.Equal(9700, compete.Score);
        Assert.Equal(3, compete.Rank);

        var exclusive = Assert.Single(result.YourExclusives);
        Assert.Equal("song_user_only", exclusive.SongId);
        Assert.Equal(9800, exclusive.Score);
        Assert.Equal(5, exclusive.Rank);
    }
}
