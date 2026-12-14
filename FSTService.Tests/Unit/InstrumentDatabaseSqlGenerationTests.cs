using System.Reflection;
using FSTService.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FSTService.Tests.Unit;

public sealed class InstrumentDatabaseSqlGenerationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentStateSongIds_PushesAccountFilterIntoEveryFallbackBranch(
        bool published)
    {
        using var dataSource = CreateUnusedDataSource();
        var database = CreateDatabase(dataSource, published);

        var sql = InvokeSql(
            database,
            "BuildCurrentStateSongIdsForAccountSql",
            true);

        Assert.Contains("le.account_id = @accountId", sql);
        Assert.Contains("snapshot.account_id = @accountId", sql);
        Assert.Contains("overlay.account_id = @accountId", sql);
        Assert.Contains("ready_sources", sql);
        Assert.Contains("missing_sources", sql);
        Assert.Contains("UNION", sql);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void CurrentStatePlayerScores_PushesTargetAccountAndOptionalSongFilters(
        bool published,
        bool includeAccountId,
        bool filterSong)
    {
        using var dataSource = CreateUnusedDataSource();
        var database = CreateDatabase(dataSource, published);
        var accountPredicate = includeAccountId
            ? " = ANY(@accountIds)"
            : " = @accountId";

        var sql = InvokeSql(
            database,
            "BuildCurrentStatePlayerScoresSql",
            filterSong,
            includeAccountId,
            false,
            true);

        Assert.Contains($"le.account_id{accountPredicate}", sql);
        Assert.Contains($"snapshot.account_id{accountPredicate}", sql);
        Assert.Contains($"overlay.account_id{accountPredicate}", sql);
        Assert.Contains("affected_songs", sql);
        Assert.Contains("fallback_ranked_rows", sql);
        Assert.Contains("JOIN ready_sources ready", sql);
        Assert.Contains("LEFT JOIN ready_sources ready", sql);

        if (filterSong)
        {
            Assert.Contains("le.song_id = @songId", sql);
            Assert.Contains("snapshot.song_id = @songId", sql);
            Assert.Contains("overlay.song_id = @songId", sql);
        }
        else
        {
            Assert.DoesNotContain("le.song_id = @songId", sql);
            Assert.DoesNotContain("snapshot.song_id = @songId", sql);
            Assert.DoesNotContain("overlay.song_id = @songId", sql);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentStatePlayerScoresForSongs_PushesSongArrayIntoFallbackBranches(
        bool published)
    {
        using var dataSource = CreateUnusedDataSource();
        var database = CreateDatabase(dataSource, published);

        var sql = InvokeSql(
            database,
            "BuildCurrentStatePlayerScoresForSongsSql",
            true);

        Assert.Contains("le.song_id = ANY(@songIds)", sql);
        Assert.Contains("snapshot.song_id = ANY(@songIds)", sql);
        Assert.Contains("overlay.song_id = ANY(@songIds)", sql);
        Assert.Contains("projection.song_id = ANY(@songIds)", sql);
        Assert.Contains("affected_songs", sql);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CurrentStatePlayerScores_HybridScopesMissingFallbackByReadySong(
        bool published)
    {
        using var dataSource = CreateUnusedDataSource();
        var database = CreateDatabase(dataSource, published);

        var sql = InvokeSql(
            database,
            "BuildCurrentStatePlayerScoresSql",
            false,
            false,
            false,
            true);

        Assert.Contains("FROM current_leaderboard_entries projection", sql);
        Assert.Contains("LEFT JOIN ready_sources ready", sql);
        Assert.Contains("WHERE ready.song_id IS NULL", sql);
        Assert.Contains("JOIN affected_songs affected", sql);
        Assert.Contains("UNION ALL", sql);
        Assert.Contains("ROW_NUMBER()", sql);
        if (published)
        {
            Assert.Contains(
                "projection.projection_generation",
                sql);
            Assert.Contains(
                "scope.projection_generation",
                sql);
        }
        else
        {
            Assert.Contains(
                "WHERE source.source_snapshot_id IS NOT NULL",
                sql);
            Assert.DoesNotContain(
                "FROM active_sources source",
                sql);
        }
    }

    [Fact]
    public void CurrentStatePlayerScores_WithoutProjection_EmitsOnlyPushedDownFallback()
    {
        using var dataSource = CreateUnusedDataSource();
        var database = CreateDatabase(dataSource, published: false);

        var sql = InvokeSql(
            database,
            "BuildCurrentStatePlayerScoresSql",
            false,
            true,
            false,
            false);

        Assert.DoesNotContain(
            "FROM current_leaderboard_entries projection",
            sql);
        Assert.Contains("WHERE FALSE", sql);
        Assert.Contains("le.account_id = ANY(@accountIds)", sql);
        Assert.Contains("snapshot.account_id = ANY(@accountIds)", sql);
        Assert.Contains("overlay.account_id = ANY(@accountIds)", sql);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CurrentStateFilteredRankings_RestrictFallbackToTargetAccountAffectedSongs(
        bool published,
        bool filterSong)
    {
        using var dataSource = CreateUnusedDataSource();
        var database = CreateDatabase(dataSource, published);

        var sql = InvokeSql(
            database,
            "BuildCurrentStatePlayerRankingsFallbackSql",
            filterSong,
            true);

        Assert.Contains("le.account_id = @accountId", sql);
        Assert.Contains("snapshot.account_id = @accountId", sql);
        Assert.Contains("overlay.account_id = @accountId", sql);
        Assert.Contains("FROM target_rows", sql);
        Assert.Contains("JOIN affected_songs affected", sql);
        Assert.Contains("LEFT JOIN ready_sources ready", sql);
        Assert.Contains("max_thresholds", sql);
        Assert.Contains("ROW_NUMBER()", sql);
        if (filterSong)
            Assert.Contains("le.song_id = @songId", sql);
    }

    private static NpgsqlDataSource CreateUnusedDataSource() =>
        NpgsqlDataSource.Create(
            "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Timeout=1");

    private static InstrumentDatabase CreateDatabase(
        NpgsqlDataSource dataSource,
        bool published)
    {
        var database = new InstrumentDatabase(
            "Solo_Guitar",
            dataSource,
            NullLogger<InstrumentDatabase>.Instance)
        {
            UsePublishedScopeSources = published,
        };
        return database;
    }

    private static string InvokeSql(
        InstrumentDatabase database,
        string methodName,
        params object[] arguments)
    {
        var method = typeof(InstrumentDatabase)
            .GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (string)method.Invoke(database, arguments)!;
    }
}
