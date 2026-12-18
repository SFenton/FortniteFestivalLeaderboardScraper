using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Tests.Helpers;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Xunit.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class BandCurrentProjectionOptimizationTests(
    ITestOutputHelper output)
{
    [Fact]
    public void BatchedSqlUsesOneMemberStatsPassInsteadOfSeven()
    {
        var baseline =
            BandCurrentProjectionBuilder
                .GetRebuildScopeSqlForTesting(false);
        var candidate =
            BandCurrentProjectionBuilder
                .GetRebuildScopeSqlForTesting(true);

        Assert.Equal(
            BandCurrentProjectionBuilder
                .LegacyMemberStatsAggregateSubqueriesPerRow,
            CountOccurrences(
                baseline,
                "FROM band_member_stats bms"));
        Assert.Equal(
            1,
            CountOccurrences(
                candidate,
                "FROM band_member_stats bms"));
        Assert.DoesNotContain(
            "LEFT JOIN LATERAL",
            baseline,
            StringComparison.Ordinal);
        Assert.Contains(
            "LEFT JOIN LATERAL",
            candidate,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultOffLegacySqlMatchesPriorSevenSubqueryGoldenShape()
    {
        var sql = NormalizeSql(
            BandCurrentProjectionBuilder
                .GetRebuildScopeSqlForTesting(false));
        var matches = Regex.Matches(
                sql,
                @"COALESCE\(\( SELECT ARRAY_AGG\((?<value>.*?) ORDER BY bms\.member_index\) FROM band_member_stats bms WHERE bms\.song_id = ChosenEntries\.song_id AND bms\.band_type = ChosenEntries\.band_type AND bms\.team_key = ChosenEntries\.team_key AND bms\.instrument_combo = ChosenEntries\.instrument_combo \), (?<empty>ARRAY\[\]::(?:TEXT|INTEGER)\[\])\) AS (?<alias>member_[a-z_]+),",
                RegexOptions.CultureInvariant)
            .Cast<Match>()
            .Select(static match => (
                Value: match.Groups["value"].Value.Trim(),
                Empty: match.Groups["empty"].Value,
                Alias: match.Groups["alias"].Value))
            .ToArray();
        var expected = new[]
        {
            (
                Value: "bms.account_id",
                Empty: "ARRAY[]::TEXT[]",
                Alias: "member_account_ids"),
            (
                Value: "COALESCE(bms.instrument_id, -1)",
                Empty: "ARRAY[]::INTEGER[]",
                Alias: "member_instrument_ids"),
            (
                Value: "COALESCE(bms.score, -1)",
                Empty: "ARRAY[]::INTEGER[]",
                Alias: "member_scores"),
            (
                Value: "COALESCE(bms.accuracy, -1)",
                Empty: "ARRAY[]::INTEGER[]",
                Alias: "member_accuracies"),
            (
                Value: "CASE WHEN bms.is_full_combo IS TRUE THEN 1 " +
                    "WHEN bms.is_full_combo IS FALSE THEN 0 ELSE -1 END",
                Empty: "ARRAY[]::INTEGER[]",
                Alias: "member_full_combos"),
            (
                Value: "COALESCE(bms.stars, -1)",
                Empty: "ARRAY[]::INTEGER[]",
                Alias: "member_stars"),
            (
                Value: "COALESCE(bms.difficulty, -1)",
                Empty: "ARRAY[]::INTEGER[]",
                Alias: "member_difficulties"),
        };

        Assert.Equal(expected, matches);
        Assert.DoesNotContain(
            "__MEMBER_STATS_",
            sql,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostgreSqlPlanContainsSevenBaselineScansAndOneCandidateScan()
    {
        using var fixture = new InMemoryMetaDatabase();
        _ = Seed(fixture, 1, 2);
        var builder = CreateBuilder(fixture);
        await builder.EnsureSchemaAsync();

        var baselinePlan = await ExplainAsync(
            fixture,
            useCandidate: false);
        var candidatePlan = await ExplainAsync(
            fixture,
            useCandidate: true);

        Assert.Equal(
            BandCurrentProjectionBuilder
                .LegacyMemberStatsAggregateSubqueriesPerRow,
            CountRelationScans(
                baselinePlan.RootElement,
                "band_member_stats"));
        Assert.Equal(
            1,
            CountRelationScans(
                candidatePlan.RootElement,
                "band_member_stats"));
    }

    [Fact]
    public async Task MemberIndexIsUniqueWithinProjectionCorrelationKey()
    {
        using var fixture = new InMemoryMetaDatabase();
        _ = Seed(fixture, 1, 1);
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using (var constraint = connection.CreateCommand())
        {
            constraint.CommandText = """
                SELECT pg_get_constraintdef(oid)
                FROM pg_constraint
                WHERE conrelid =
                      'public.band_member_stats'::regclass
                  AND contype = 'p'
                """;
            Assert.Equal(
                "PRIMARY KEY (song_id, band_type, team_key, " +
                "instrument_combo, member_index)",
                await constraint.ExecuteScalarAsync());
        }

        await using var duplicate = connection.CreateCommand();
        duplicate.CommandText = """
            INSERT INTO band_member_stats (
                song_id,
                band_type,
                team_key,
                instrument_combo,
                member_index,
                account_id,
                instrument_id,
                score,
                accuracy,
                is_full_combo,
                stars,
                difficulty
            )
            SELECT song_id,
                   band_type,
                   team_key,
                   instrument_combo,
                   member_index,
                   account_id,
                   instrument_id,
                   score,
                   accuracy,
                   is_full_combo,
                   stars,
                   difficulty
            FROM band_member_stats
            LIMIT 1
            """;
        var exception =
            await Assert.ThrowsAsync<PostgresException>(
                () => duplicate.ExecuteNonQueryAsync());

        Assert.Equal(
            PostgresErrorCodes.UniqueViolation,
            exception.SqlState);
    }

    [Fact]
    public async Task EmptyScopeSetPreservesNoWorkContract()
    {
        using var fixture = new InMemoryMetaDatabase();
        var builder = CreateBuilder(fixture);

        var baseline = await builder.RefreshScopesAsync(
            [],
            ProductionOptions(useCandidate: false));
        var candidate = await builder.RefreshScopesAsync(
            [],
            ProductionOptions(useCandidate: true));

        Assert.Equal(0, baseline.ScopeCount);
        Assert.Equal(0, candidate.ScopeCount);
        Assert.Equal(
            BandCurrentProjectionOperationMetrics.Empty,
            baseline.OperationMetrics);
        Assert.Equal(
            BandCurrentProjectionOperationMetrics.Empty,
            candidate.OperationMetrics);
    }

    [Fact]
    public async Task LargeBoundedScopesPreserveExactOutputAndReduceLookupPasses()
    {
        const int songCount = 64;
        const int teamsPerSong = 32;
        using var baselineFixture = new InMemoryMetaDatabase();
        using var candidateFixture = new InMemoryMetaDatabase();
        var scopes = Seed(
            baselineFixture,
            songCount,
            teamsPerSong);
        _ = Seed(
            candidateFixture,
            songCount,
            teamsPerSong);

        var baseline = await CreateBuilder(baselineFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: false));
        var candidate = await CreateBuilder(candidateFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true));

        Assert.Equal(songCount, baseline.ScopeCount);
        Assert.Equal(songCount, candidate.ScopeCount);
        Assert.Equal(baseline.InsertedRows, candidate.InsertedRows);
        var baselineStateHash =
            await StateHashAsync(baselineFixture);
        var candidateStateHash =
            await StateHashAsync(candidateFixture);
        Assert.Equal(
            baselineStateHash,
            candidateStateHash);
        Assert.Equal(
            baseline.OperationMetrics!.SuccessfulScopeTransactions,
            candidate.OperationMetrics!.SuccessfulScopeTransactions);
        Assert.Equal(
            baseline.OperationMetrics
                .DerivedSuccessfulScopeCommandExecutions,
            candidate.OperationMetrics
                .DerivedSuccessfulScopeCommandExecutions);
        Assert.Equal(
            baseline.OperationMetrics
                .DerivedSuccessfulScopeRoundTrips,
            candidate.OperationMetrics
                .DerivedSuccessfulScopeRoundTrips);
        Assert.Equal(
            baseline.InsertedRows *
            BandCurrentProjectionBuilder
                .LegacyMemberStatsAggregateSubqueriesPerRow,
            baseline.OperationMetrics
                .DerivedMemberStatsAggregationPasses);
        Assert.Equal(
            candidate.InsertedRows,
            candidate.OperationMetrics
                .DerivedMemberStatsAggregationPasses);

        output.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    scenario = "large-bounded",
                    scopes = songCount,
                    rows = baseline.InsertedRows,
                    baselineStateSha256 =
                        baselineStateHash,
                    candidateStateSha256 =
                        candidateStateHash,
                    baselineElapsedMs =
                        baseline.TotalElapsedMs,
                    candidateElapsedMs =
                        candidate.TotalElapsedMs,
                    elapsedDeltaPercent =
                        Math.Round(
                            (
                                candidate.TotalElapsedMs -
                                baseline.TotalElapsedMs
                            ) /
                            baseline.TotalElapsedMs *
                            100,
                            3),
                    baselineTransactions =
                        baseline.OperationMetrics
                            .SuccessfulScopeTransactions,
                    candidateTransactions =
                        candidate.OperationMetrics
                            .SuccessfulScopeTransactions,
                    baselineDerivedCommands =
                        baseline.OperationMetrics
                            .DerivedSuccessfulScopeCommandExecutions,
                    candidateDerivedCommands =
                        candidate.OperationMetrics
                            .DerivedSuccessfulScopeCommandExecutions,
                    baselineDerivedRoundTrips =
                        baseline.OperationMetrics
                            .DerivedSuccessfulScopeRoundTrips,
                    candidateDerivedRoundTrips =
                        candidate.OperationMetrics
                            .DerivedSuccessfulScopeRoundTrips,
                    baselineDerivedMemberStatsPasses =
                        baseline.OperationMetrics
                            .DerivedMemberStatsAggregationPasses,
                    candidateDerivedMemberStatsPasses =
                        candidate.OperationMetrics
                            .DerivedMemberStatsAggregationPasses,
                    derivedMemberStatsPassDeltaPercent =
                        Math.Round(
                            (
                                candidate.OperationMetrics
                                    .DerivedMemberStatsAggregationPasses -
                                baseline.OperationMetrics
                                    .DerivedMemberStatsAggregationPasses
                            ) /
                            (double)baseline.OperationMetrics
                                .DerivedMemberStatsAggregationPasses *
                            100,
                            3),
                }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopeParallelRefreshPreservesSequentialOutput(
        bool useCandidate)
    {
        const int songCount = 48;
        const int teamsPerSong = 12;
        using var sequentialFixture = new InMemoryMetaDatabase();
        using var parallelFixture = new InMemoryMetaDatabase();
        var scopes = Seed(sequentialFixture, songCount, teamsPerSong);
        _ = Seed(parallelFixture, songCount, teamsPerSong);
        var completed = new System.Collections.Concurrent.ConcurrentBag<BandCurrentProjectionScopeKey>();

        var sequential = await CreateBuilder(sequentialFixture)
            .RefreshScopesAsync(scopes, ProductionOptions(useCandidate));
        var parallel = await CreateBuilder(parallelFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate, maxParallelScopes: 6),
                onScopeCompleted: completed.Add);

        Assert.Equal(songCount, sequential.ScopeCount);
        Assert.Equal(sequential.ScopeCount, parallel.ScopeCount);
        Assert.Equal(0, parallel.FailedScopes);
        Assert.Equal(sequential.SuccessfulScopes, parallel.SuccessfulScopes);
        Assert.Equal(sequential.InsertedRows, parallel.InsertedRows);
        Assert.Equal(sequential.Scopes.Count, parallel.Scopes.Count);
        Assert.Equal(songCount, completed.Distinct().Count());
        Assert.Equal(
            await StateHashAsync(sequentialFixture),
            await StateHashAsync(parallelFixture));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task PerSongPublishPreservesSingleTransactionPublishOutput(
        int publishParallelism)
    {
        const int songCount = 24;
        const int teamsPerSong = 10;
        using var legacyFixture = new InMemoryMetaDatabase();
        using var perSongFixture = new InMemoryMetaDatabase();
        var scopes = Seed(legacyFixture, songCount, teamsPerSong);
        _ = Seed(perSongFixture, songCount, teamsPerSong);
        await PrimeAsync(legacyFixture, scopes);
        await PrimeAsync(perSongFixture, scopes);
        var changedSongs = scopes
            .Where(static (_, index) => index % 2 == 0)
            .Select(static scope => scope.SongId)
            .ToArray();
        await MarkSourceChangedAsync(legacyFixture, changedSongs);
        await MarkSourceChangedAsync(perSongFixture, changedSongs);

        var legacy = await CreateBuilder(legacyFixture)
            .RefreshScopesAsync(scopes, ProductionOptions(useCandidate: true, maxParallelScopes: 6));
        var perSong = await CreateBuilder(perSongFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true, maxParallelScopes: 6, publishParallelism: publishParallelism));

        Assert.Equal(changedSongs.Length, legacy.ScopeCount);
        Assert.Equal(legacy.ScopeCount, perSong.ScopeCount);
        Assert.Equal(0, perSong.FailedScopes);
        Assert.True(perSong.PublishResult.Published);
        Assert.Equal(legacy.PublishResult.ReadyScopes, perSong.PublishResult.ReadyScopes);
        Assert.Equal(legacy.PublishResult.PublishedScopes, perSong.PublishResult.PublishedScopes);
        Assert.Equal(legacy.PublishResult.PublishedRows, perSong.PublishResult.PublishedRows);
        Assert.Equal(legacy.PublishResult.DeletedRows, perSong.PublishResult.DeletedRows);
        Assert.Equal(changedSongs.Length * teamsPerSong, perSong.PublishResult.DeletedRows);
        Assert.Equal(legacy.CandidateRowsDeleted, perSong.CandidateRowsDeleted);
        Assert.Equal(legacy.DeletedRows, perSong.DeletedRows);
        Assert.Equal(0, await UnpublishedGenerationRowCountAsync(perSongFixture));
        Assert.Equal(
            await StateHashAsync(legacyFixture),
            await StateHashAsync(perSongFixture));
    }

    [Fact]
    public async Task PerSongPublishClosesGlobalPublicationGateBeforeAnySongCommits()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 3, 4);
        await PrimeAsync(fixture, scopes);
        var primedGeneration = await GlobalGenerationAsync(fixture);
        await ExecuteSqlAsync(fixture, """
            CREATE TABLE fst_test_publish_gate (
                state_generation BIGINT,
                published_generation BIGINT);

            CREATE FUNCTION fst_test_record_publish_gate()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                INSERT INTO fst_test_publish_gate
                SELECT current_generation, NEW.published_generation
                FROM band_current_projection_state
                WHERE id = TRUE;
                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER fst_test_record_publish_gate
            AFTER UPDATE OF published_generation ON band_current_projection_scope
            FOR EACH ROW
            WHEN (NEW.published_generation IS DISTINCT FROM OLD.published_generation)
            EXECUTE FUNCTION fst_test_record_publish_gate();
            """);
        await MarkSourceChangedAsync(fixture, scopes.Select(static scope => scope.SongId).ToArray());

        var refreshed = await CreateBuilder(fixture).RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true, publishParallelism: 2));
        var generation = refreshed.PublishResult.Generation;

        Assert.True(generation > primedGeneration);
        Assert.Equal(3, refreshed.PublishResult.PublishedScopes);
        var observed = await ReadPublishGateObservationsAsync(fixture);
        Assert.Equal(3, observed.Count);
        // Every song's flip committed while the global generation already
        // differed from the previously published one, so the scrape
        // publication gate was closed before any song became visible.
        Assert.All(observed, row => Assert.Equal((generation, generation), row));
        Assert.Equal(generation, await GlobalGenerationAsync(fixture));
    }

    [Fact]
    public async Task PerSongPublishCancelledAfterGateAdvanceReconcilesStateAndRetryPublishes()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 2, 4);
        await PrimeAsync(fixture, scopes);
        var primedGeneration = await GlobalGenerationAsync(fixture);
        await ExecuteSqlAsync(fixture, """
            CREATE FUNCTION fst_test_stall_band_publish()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                PERFORM pg_sleep(60);
                RETURN NEW;
            END;
            $$;

            CREATE TRIGGER fst_test_stall_band_publish
            BEFORE UPDATE OF published_generation ON band_current_projection_scope
            FOR EACH ROW
            WHEN (NEW.published_generation IS DISTINCT FROM OLD.published_generation)
            EXECUTE FUNCTION fst_test_stall_band_publish();
            """);
        await MarkSourceChangedAsync(fixture, scopes.Select(static scope => scope.SongId).ToArray());
        using var cancellation = new CancellationTokenSource();

        var refresh = CreateBuilder(fixture).RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true, publishParallelism: 2),
            cancellation.Token);
        await WaitForStalledPublishAsync(fixture);
        Assert.True(await GlobalGenerationAsync(fixture) > primedGeneration);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Equal(primedGeneration, await GlobalGenerationAsync(fixture));

        await TerminateStalledPublishBackendsAsync(fixture);
        await ExecuteSqlAsync(fixture, """
            DROP TRIGGER fst_test_stall_band_publish ON band_current_projection_scope;
            DROP FUNCTION fst_test_stall_band_publish();
            """);
        var retry = await CreateBuilder(fixture).RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true, publishParallelism: 2));

        Assert.Equal(2, retry.ScopeCount);
        Assert.Equal(2, retry.PublishResult.PublishedScopes);
        Assert.Equal(retry.PublishResult.Generation, await GlobalGenerationAsync(fixture));
        Assert.Equal(0, await UnpublishedGenerationRowCountAsync(fixture));
        Assert.Equal(8, await ProjectionRowCountAsync(fixture));
    }

    [Fact]
    public async Task PerSongPublishFailureRollsBackAndRetryPublishes()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 2, 4);
        await CreateInsertFailureTriggerAsync(fixture);
        var builder = CreateBuilder(fixture);

        var failed = await builder.RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true, publishParallelism: 4));

        Assert.Equal(2, failed.FailedScopes);
        Assert.False(failed.PublishResult.Published);
        Assert.Equal(2, failed.PublishResult.FailedScopes);
        Assert.Equal(0, await ProjectionRowCountAsync(fixture));

        await DropInsertFailureTriggerAsync(fixture);
        var retry = await builder.RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true, publishParallelism: 4));

        Assert.Equal(0, retry.FailedScopes);
        Assert.True(retry.PublishResult.Published);
        Assert.Equal(2, retry.PublishResult.PublishedScopes);
        Assert.Equal("ready", await ScopeStatusAsync(fixture, scopes[0]));
        Assert.Equal(8, await ProjectionRowCountAsync(fixture));
        Assert.Equal(0, await UnpublishedGenerationRowCountAsync(fixture));
    }

    [Fact]
    public async Task PerSongPublishFailureReconciliationDoesNotLowerPrePublishCurrentGeneration()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 2, 4);
        await PrimeAsync(fixture, scopes);

        long publishedGeneration;
        await using (var conn = await fixture.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT MAX(published_generation)
                FROM band_current_projection_scope;
                """;
            publishedGeneration = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }

        // Simulate an earlier empty-delta publication commit that advanced
        // current_generation beyond MAX(published_generation).
        var prePublishCurrentGeneration = publishedGeneration + 10;
        await using (var conn = await fixture.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE band_current_projection_state
                SET current_generation = @gen,
                    updated_at = now()
                WHERE id = TRUE;
                """;
            cmd.Parameters.AddWithValue("gen", prePublishCurrentGeneration);
            await cmd.ExecuteNonQueryAsync();
        }

        await MarkSourceChangedAsync(fixture, [scopes[0].SongId]);
        var builder = CreateBuilder(fixture);
        builder.BeforePerSongPublishParallelLoopTestHook =
            () => throw new OperationCanceledException(
                "Simulated interruption after global generation bump.");

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => builder.RefreshScopesAsync(
                [scopes[0]],
                ProductionOptions(useCandidate: true, publishParallelism: 2)));

        await using (var conn = await fixture.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT current_generation
                FROM band_current_projection_state
                WHERE id = TRUE;
                """;
            var reconciledGeneration =
                Convert.ToInt64(await cmd.ExecuteScalarAsync());
            // Must undo the tentative bump (prePublishCurrentGeneration + 1)
            // without regressing below prePublishCurrentGeneration to publishedGeneration.
            Assert.Equal(prePublishCurrentGeneration, reconciledGeneration);
        }
    }

    [Fact]
    public async Task PerSongPublishCleansUnsettledScopeCandidatesOnly()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 3, 4);
        await PrimeAsync(fixture, scopes);
        var builder = CreateBuilder(fixture);

        // Stage an unpublished candidate for song 1, then mark it failed so the
        // candidate is neither published nor the ready generation.
        await MarkSourceChangedAsync(fixture, [scopes[1].SongId]);
        var staged = await builder.RefreshScopesAsync(
            [scopes[1]],
            new BandCurrentProjectionRebuildOptions { PublishOnSuccess = false, SkipUnchangedScopes = false });
        var stagedGeneration = Assert.Single(staged.Scopes).Generation;
        await SetScopeStatusAsync(fixture, scopes[1], "failed");
        Assert.Equal(4, await UnpublishedGenerationRowCountAsync(fixture));

        await MarkSourceChangedAsync(fixture, [scopes[0].SongId]);
        var refreshed = await builder.RefreshScopesAsync(
            [scopes[0]],
            ProductionOptions(useCandidate: true, publishParallelism: 4));

        Assert.True(refreshed.PublishResult.Published);
        Assert.Equal(4, refreshed.CandidateRowsDeleted);
        Assert.Equal(0, await UnpublishedGenerationRowCountAsync(fixture));
        Assert.Equal(12, await ProjectionRowCountAsync(fixture));
        Assert.NotEqual(0, stagedGeneration);
    }

    [Fact]
    public void InterleaveByBandTypeAlternatesBandTypesAndKeepsEveryScopeOnce()
    {
        BandCurrentProjectionScopeKey Scope(string songId, string bandType) =>
            new(songId, bandType, "overall", string.Empty);
        var scopes = new[]
        {
            Scope("a", "Band_Quad"),
            Scope("b", "Band_Quad"),
            Scope("c", "Band_Quad"),
            Scope("d", "Band_Duets"),
            Scope("e", "Band_Trios"),
            Scope("f", "Band_Duets"),
        };

        var ordered = BandCurrentProjectionBuilder.InterleaveByBandType(scopes);

        Assert.Equal(
            ["d", "a", "e", "f", "b", "c"],
            ordered.Select(static scope => scope.SongId));
    }

    [Fact]
    public void InterleaveByBandTypeStartsSongWideOverallScopesFirst()
    {
        BandCurrentProjectionScopeKey Scope(string songId, string bandType, string rankingScope) =>
            new(songId, bandType, rankingScope, rankingScope == "combo" ? "c1" : string.Empty);
        var scopes = new[]
        {
            Scope("a", "Band_Duets", "combo"),
            Scope("b", "Band_Duets", "combo"),
            Scope("c", "Band_Duets", "overall"),
            Scope("d", "Band_Quad", "combo"),
            Scope("e", "Band_Quad", "overall"),
            Scope("f", "Band_Quad", "overall"),
        };

        var ordered = BandCurrentProjectionBuilder.InterleaveByBandType(scopes);

        Assert.Equal(
            ["c", "e", "a", "f", "b", "d"],
            ordered.Select(static scope => scope.SongId));
        Assert.Equal(scopes.Length, ordered.Distinct().Count());
    }

    [Fact]
    public async Task MissingMemberRowsPreserveBaselineCandidateParity()
    {
        using var baselineFixture = new InMemoryMetaDatabase();
        using var candidateFixture = new InMemoryMetaDatabase();
        var scopes = Seed(baselineFixture, 1, 2);
        _ = Seed(candidateFixture, 1, 2);
        await RemoveMemberRowsAsync(baselineFixture);
        await RemoveMemberRowsAsync(candidateFixture);

        _ = await CreateBuilder(baselineFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: false));
        _ = await CreateBuilder(candidateFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true));

        Assert.Equal(
            await StateHashAsync(baselineFixture),
            await StateHashAsync(candidateFixture));
        var baselinePartial = await ReadMemberProjectionAsync(
            baselineFixture,
            "account-000-000-a:account-000-000-b");
        var candidatePartial = await ReadMemberProjectionAsync(
            candidateFixture,
            "account-000-000-a:account-000-000-b");
        AssertMemberProjectionEqual(
            baselinePartial,
            candidatePartial);
        Assert.Equal(
            ["account-000-000-a"],
            baselinePartial.AccountIds);
        Assert.Equal([0], baselinePartial.InstrumentIds);

        var baselineMissing = await ReadMemberProjectionAsync(
            baselineFixture,
            "account-000-001-a:account-000-001-b");
        var candidateMissing = await ReadMemberProjectionAsync(
            candidateFixture,
            "account-000-001-a:account-000-001-b");
        AssertMemberProjectionEqual(
            baselineMissing,
            candidateMissing);
        Assert.Empty(baselineMissing.AccountIds);
        Assert.Empty(baselineMissing.InstrumentIds);
        Assert.Empty(baselineMissing.Scores);
        Assert.Empty(baselineMissing.Accuracies);
        Assert.Empty(baselineMissing.FullCombos);
        Assert.Empty(baselineMissing.Stars);
        Assert.Empty(baselineMissing.Difficulties);
    }

    [Fact]
    public async Task NullMemberStatColumnsPreserveBaselineCandidateParity()
    {
        using var baselineFixture = new InMemoryMetaDatabase();
        using var candidateFixture = new InMemoryMetaDatabase();
        var scopes = Seed(baselineFixture, 1, 1);
        _ = Seed(candidateFixture, 1, 1);
        await NullMemberStatColumnsAsync(baselineFixture);
        await NullMemberStatColumnsAsync(candidateFixture);

        _ = await CreateBuilder(baselineFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: false));
        _ = await CreateBuilder(candidateFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true));

        Assert.Equal(
            await StateHashAsync(baselineFixture),
            await StateHashAsync(candidateFixture));
        var baseline = await ReadMemberProjectionAsync(
            baselineFixture,
            "account-000-000-a:account-000-000-b");
        var candidate = await ReadMemberProjectionAsync(
            candidateFixture,
            "account-000-000-a:account-000-000-b");
        AssertMemberProjectionEqual(baseline, candidate);
        Assert.Equal(
            [
                "account-000-000-a",
                "account-000-000-b",
            ],
            baseline.AccountIds);
        Assert.Equal([-1, 1], baseline.InstrumentIds);
        Assert.Equal([-1, 499_999], baseline.Scores);
        Assert.Equal([-1, 979_999], baseline.Accuracies);
        Assert.Equal([-1, 0], baseline.FullCombos);
        Assert.Equal([-1, 4], baseline.Stars);
        Assert.Equal([-1, 3], baseline.Difficulties);
    }

    [Fact]
    public async Task AllUnchangedScopesProduceNoCandidateWrites()
    {
        using var baselineFixture = new InMemoryMetaDatabase();
        using var candidateFixture = new InMemoryMetaDatabase();
        var scopes = Seed(baselineFixture, 4, 4);
        _ = Seed(candidateFixture, 4, 4);
        await PrimeAsync(baselineFixture, scopes);
        await PrimeAsync(candidateFixture, scopes);
        var beforeBaseline =
            await StateHashAsync(baselineFixture);
        var beforeCandidate =
            await StateHashAsync(candidateFixture);

        var baseline = await CreateBuilder(baselineFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: false));
        var candidate = await CreateBuilder(candidateFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true));

        Assert.Equal(0, baseline.ScopeCount);
        Assert.Equal(0, candidate.ScopeCount);
        Assert.Equal(0, baseline.InsertedRows);
        Assert.Equal(0, candidate.InsertedRows);
        Assert.Equal(
            BandCurrentProjectionOperationMetrics.Empty,
            baseline.OperationMetrics);
        Assert.Equal(
            BandCurrentProjectionOperationMetrics.Empty,
            candidate.OperationMetrics);
        Assert.Equal(
            beforeBaseline,
            await StateHashAsync(baselineFixture));
        Assert.Equal(
            beforeCandidate,
            await StateHashAsync(candidateFixture));
        Assert.Equal(beforeBaseline, beforeCandidate);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ChangedScopeFilteringPreservesOneAndMixedScopeParity(
        int changedScopes)
    {
        using var baselineFixture = new InMemoryMetaDatabase();
        using var candidateFixture = new InMemoryMetaDatabase();
        var scopes = Seed(baselineFixture, 6, 4);
        _ = Seed(candidateFixture, 6, 4);
        await PrimeAsync(baselineFixture, scopes);
        await PrimeAsync(candidateFixture, scopes);
        var changedSongIds = scopes
            .Take(changedScopes)
            .Select(static scope => scope.SongId)
            .ToArray();
        await MarkSourceChangedAsync(
            baselineFixture,
            changedSongIds);
        await MarkSourceChangedAsync(
            candidateFixture,
            changedSongIds);

        var baseline = await CreateBuilder(baselineFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: false));
        var candidate = await CreateBuilder(candidateFixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true));

        Assert.Equal(changedScopes, baseline.ScopeCount);
        Assert.Equal(changedScopes, candidate.ScopeCount);
        Assert.Equal(
            await StateHashAsync(baselineFixture),
            await StateHashAsync(candidateFixture));
        Assert.Equal(
            baseline.OperationMetrics!
                .DerivedMemberStatsAggregationPasses,
            candidate.OperationMetrics!
                .DerivedMemberStatsAggregationPasses *
            BandCurrentProjectionBuilder
                .LegacyMemberStatsAggregateSubqueriesPerRow);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ChangedScopeFilteringCallbackSelectedDenominatorAndSuccessfulCallbacksMatchChangedScopeCount(
        int changedScopes)
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 6, 4);
        await PrimeAsync(fixture, scopes);
        var changedSongIds = scopes
            .Take(changedScopes)
            .Select(static scope => scope.SongId)
            .ToArray();
        await MarkSourceChangedAsync(fixture, changedSongIds);

        IReadOnlyCollection<BandCurrentProjectionScopeKey>? finalizedScopes = null;
        var finalizedInvocations = 0;
        var completedScopes = new List<BandCurrentProjectionScopeKey>();
        var completedLock = new object();

        var result = await CreateBuilder(fixture).RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true),
            CancellationToken.None,
            onScopesFinalized: selected =>
            {
                finalizedInvocations++;
                finalizedScopes = selected;
            },
            onScopeCompleted: scope =>
            {
                lock (completedLock)
                    completedScopes.Add(scope);
            });

        // The callback's selected denominator reflects the actually changed
        // scopes only, after unchanged-scope filtering — not the full,
        // pre-filter candidate set of 6 scopes provided as input.
        Assert.Equal(1, finalizedInvocations);
        Assert.Equal(changedScopes, finalizedScopes!.Count);
        Assert.Equal(changedScopes, result.ScopeCount);
        Assert.Equal(changedScopes, completedScopes.Count);
        Assert.Equal(0, result.FailedScopes);
        Assert.Equal(
            finalizedScopes.OrderBy(static s => s.SongId, StringComparer.Ordinal),
            completedScopes.OrderBy(static s => s.SongId, StringComparer.Ordinal));
    }

    [Fact]
    public async Task AllScopesUnchangedInvokesFinalizedCallbackOnceWithZeroSelectedAndNoCompletions()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 3, 2);
        await PrimeAsync(fixture, scopes);

        IReadOnlyCollection<BandCurrentProjectionScopeKey>? finalizedScopes = null;
        var finalizedInvocations = 0;
        var completedCount = 0;

        var result = await CreateBuilder(fixture).RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true),
            CancellationToken.None,
            onScopesFinalized: selected =>
            {
                finalizedInvocations++;
                finalizedScopes = selected;
            },
            onScopeCompleted: _ => Interlocked.Increment(ref completedCount));

        Assert.Equal(1, finalizedInvocations);
        Assert.Empty(finalizedScopes!);
        Assert.Equal(0, result.ScopeCount);
        Assert.Equal(0, completedCount);
    }

    [Fact]
    public async Task CandidateFailureRollsBackAndRetryPublishes()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 1, 4);
        await CreateInsertFailureTriggerAsync(fixture);
        var builder = CreateBuilder(fixture);

        var failed = await builder.RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true));

        Assert.Equal(1, failed.FailedScopes);
        Assert.False(failed.PublishResult.Published);
        Assert.Equal(
            "failed",
            await ScopeStatusAsync(
                fixture,
                scopes[0]));
        Assert.Equal(0, await ProjectionRowCountAsync(fixture));

        await DropInsertFailureTriggerAsync(fixture);
        var retry = await builder.RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true));

        Assert.Equal(0, retry.FailedScopes);
        Assert.True(retry.PublishResult.Published);
        Assert.Equal(
            "ready",
            await ScopeStatusAsync(
                fixture,
                scopes[0]));
        Assert.True(await ProjectionRowCountAsync(fixture) > 0);
    }

    [Fact]
    public async Task FailedScopeIsSelectedButDoesNotInvokeSuccessfulCompletionUntilRetrySucceeds()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 1, 4);
        await CreateInsertFailureTriggerAsync(fixture);
        var builder = CreateBuilder(fixture);

        IReadOnlyCollection<BandCurrentProjectionScopeKey>? finalizedScopes = null;
        var completedScopes = new List<BandCurrentProjectionScopeKey>();

        var failed = await builder.RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true),
            CancellationToken.None,
            onScopesFinalized: selected => finalizedScopes = selected,
            onScopeCompleted: scope => completedScopes.Add(scope));

        // The scope was selected (it's part of the finalized denominator) but
        // its rebuild failed, so the successful-completion callback must not
        // have fired for it.
        Assert.Single(finalizedScopes!);
        Assert.Equal(1, failed.FailedScopes);
        Assert.Empty(completedScopes);

        await DropInsertFailureTriggerAsync(fixture);
        var retry = await builder.RefreshScopesAsync(
            scopes,
            ProductionOptions(useCandidate: true),
            CancellationToken.None,
            onScopesFinalized: selected => finalizedScopes = selected,
            onScopeCompleted: scope => completedScopes.Add(scope));

        Assert.Equal(0, retry.FailedScopes);
        Assert.Single(completedScopes);
        Assert.Equal(scopes[0], completedScopes[0]);
    }

    [Fact]
    public async Task PreCancelledCandidateLeavesNoProjectionState()
    {
        using var fixture = new InMemoryMetaDatabase();
        var scopes = Seed(fixture, 1, 2);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateBuilder(fixture).RefreshScopesAsync(
                scopes,
                ProductionOptions(useCandidate: true),
                cancellation.Token));

        Assert.Equal(0, await ProjectionRowCountAsync(fixture));
        Assert.Null(await ScopeStatusAsync(fixture, scopes[0]));
    }

    [Fact]
    public async Task ComboMapMatchesComboExpressionInsideAndOutsideItsDomain()
    {
        using var fixture = new InMemoryMetaDatabase();
        string[] inDomain =
        [
            "", "0", "10", "0:1", "1:0", "0:3", "3:0", "2:2", "0:10", "10:10", "0:2:2:9",
            "4:5:6", "8:7:6:5", "0:1:2:3", "3:3:3:3", "10:9:8:7", "0:0:0:10",
        ];
        string[] outsideDomain = ["11", "0:12", "0:1:2:3:4", "01:1", "7:7:7:7:7:7"];
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = BandCurrentProjectionBuilder.GetComboIdComparisonSqlForTesting();
        command.Parameters.AddWithValue("combos", inDomain.Concat(outsideDomain).ToArray());

        var rows = new Dictionary<string, (string Expression, string Mapped, bool InMap)>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                rows[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2), reader.GetBoolean(3));
        }

        Assert.Equal(inDomain.Length + outsideDomain.Length, rows.Count);
        foreach (var (combo, row) in rows)
            Assert.True(row.Expression == row.Mapped, $"combo '{combo}': expression '{row.Expression}' != mapped '{row.Mapped}'");
        Assert.All(inDomain, combo => Assert.True(rows[combo].InMap, combo));
        Assert.All(outsideDomain, combo => Assert.False(rows[combo].InMap, combo));
        Assert.Equal("Solo_Guitar+Solo_Bass", rows["1:0"].Mapped);
        Assert.Equal("Solo_Guitar+Solo_Drums", rows["3:0"].Mapped);
        Assert.Equal("Solo_Guitar", rows["0:10"].Mapped);
        Assert.Equal(string.Empty, rows[string.Empty].Mapped);
    }

    [Fact]
    public void PairSourceReadsSourceTablesOnceAndScopeSqlReadsOnlyThePairSource()
    {
        var pairSource = BandCurrentProjectionBuilder.GetPairSourceSqlForTesting();
        var scopeSql = BandCurrentProjectionBuilder.GetRebuildScopeFromPairSourceSqlForTesting();

        Assert.Equal(1, CountOccurrences(pairSource, "FROM band_entries be"));
        Assert.Equal(1, CountOccurrences(pairSource, "FROM band_member_stats bms"));
        Assert.DoesNotContain("ChosenEntries.", pairSource, StringComparison.Ordinal);
        Assert.Contains("SELECT * FROM _band_pair_source", scopeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("band_entries", scopeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("band_member_stats", scopeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("__MEMBER_STATS_", scopeSql, StringComparison.Ordinal);
    }

    [Fact]
    public void GroupBySourcePairKeepsEveryScopeOnceOverallFirstAndAlternatesBandTypes()
    {
        static BandCurrentProjectionScopeKey Scope(string songId, string bandType, string comboId) =>
            new(songId, bandType, comboId.Length == 0 ? "overall" : "combo", comboId);
        var scopes = new[]
        {
            Scope("a", "Band_Duets", "x"),
            Scope("b", "Band_Quad", string.Empty),
            Scope("a", "Band_Duets", string.Empty),
            Scope("c", "Band_Duets", "y"),
            Scope("d", "Band_Trios", "z"),
            Scope("d", "Band_Trios", "w"),
        };

        var pairs = BandCurrentProjectionBuilder.GroupBySourcePair(scopes);

        Assert.Equal(
            ["a/Band_Duets", "b/Band_Quad", "d/Band_Trios", "c/Band_Duets"],
            pairs.Select(static pair => $"{pair[0].SongId}/{pair[0].BandType}"));
        Assert.Equal(["overall", "combo"], pairs[0].Select(static scope => scope.RankingScope));
        Assert.Equal(["w", "z"], pairs[2].Select(static scope => scope.ScopeComboId));
        Assert.Equal(
            scopes.OrderBy(static scope => scope.ToString(), StringComparer.Ordinal),
            pairs.SelectMany(static pair => pair).OrderBy(static scope => scope.ToString(), StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task PairBatchedRefreshPreservesPerScopeOutput(bool primed, bool skipUnchanged)
    {
        using var perScopeFixture = new InMemoryMetaDatabase();
        using var pairFixture = new InMemoryMetaDatabase();
        await SeedMixedPairsAsync(perScopeFixture);
        await SeedMixedPairsAsync(pairFixture);
        var scopes = await PairTestScopesAsync(perScopeFixture);
        Assert.Equal(scopes, await PairTestScopesAsync(pairFixture));
        Assert.Contains(scopes, static scope => scope.RankingScope == "combo");
        if (primed)
        {
            await PrimeAsync(perScopeFixture, scopes);
            await PrimeAsync(pairFixture, scopes);
            string[] changedSongs = ["song-000", "song-003"];
            await MarkSourceChangedAsync(perScopeFixture, changedSongs);
            await MarkSourceChangedAsync(pairFixture, changedSongs);
        }

        var perScopeOptions = ProductionOptions(
            useCandidate: true,
            skipUnchanged: skipUnchanged,
            maxParallelScopes: 6,
            publishParallelism: 4);
        var perScope = await CreateBuilder(perScopeFixture)
            .RefreshScopesAsync(scopes, perScopeOptions);
        var completed = new System.Collections.Concurrent.ConcurrentBag<BandCurrentProjectionScopeKey>();
        var pair = await CreateBuilder(pairFixture)
            .RefreshScopesAsync(
                scopes,
                perScopeOptions with { BatchScopesBySourcePair = true },
                onScopeCompleted: completed.Add);

        Assert.True(perScope.ScopeCount > 0);
        if (!skipUnchanged)
            Assert.Equal(scopes.Count, pair.ScopeCount);
        Assert.Equal(perScope.ScopeCount, pair.ScopeCount);
        Assert.Equal(0, pair.FailedScopes);
        Assert.Equal(perScope.SuccessfulScopes, pair.SuccessfulScopes);
        Assert.Equal(perScope.InsertedRows, pair.InsertedRows);
        Assert.Equal(perScope.DeletedRows, pair.DeletedRows);
        Assert.True(pair.PublishResult.Published);
        Assert.Equal(perScope.PublishResult.PublishedRows, pair.PublishResult.PublishedRows);
        Assert.Equal(pair.ScopeCount, completed.Distinct().Count());
        Assert.Equal(
            await StateHashAsync(perScopeFixture),
            await StateHashAsync(pairFixture));

        var refreshedPairs = pair.Scopes
            .Select(static scope => (scope.SongId, scope.BandType))
            .Distinct()
            .ToArray();
        Assert.Equal(refreshedPairs.Length, pair.OperationMetrics!.SuccessfulScopeTransactions);
        Assert.Equal(
            await NonOverThresholdSourceRowsAsync(pairFixture, refreshedPairs),
            pair.OperationMetrics.DerivedMemberStatsAggregationPasses);
        Assert.True(
            pair.OperationMetrics.DerivedMemberStatsAggregationPasses
            < perScope.OperationMetrics!.DerivedMemberStatsAggregationPasses);
        Assert.True(
            pair.OperationMetrics.SuccessfulScopeTransactions
            < perScope.OperationMetrics.SuccessfulScopeTransactions);
    }

    [Fact]
    public async Task PairBatchedFailureMarksEveryPairScopeFailedAndRetryPublishes()
    {
        using var fixture = new InMemoryMetaDatabase();
        await SeedMixedPairsAsync(fixture);
        var scopes = await PairTestScopesAsync(fixture);
        await CreateInsertFailureTriggerAsync(fixture);
        var builder = CreateBuilder(fixture);
        var options = ProductionOptions(useCandidate: true, maxParallelScopes: 4) with
        {
            BatchScopesBySourcePair = true,
        };
        var completed = 0;
        IReadOnlyCollection<BandCurrentProjectionScopeKey> selected = [];

        var failed = await builder.RefreshScopesAsync(
            scopes,
            options,
            onScopesFinalized: scopesToRefresh => selected = scopesToRefresh,
            onScopeCompleted: _ => Interlocked.Increment(ref completed));

        // Every selected scope here belongs to a pair with source rows, so the
        // first insert of each pair fails the whole pair transaction.
        Assert.True(selected.Count > 0);
        Assert.Equal(selected.Count, failed.ScopeCount);
        Assert.Equal(selected.Count, failed.FailedScopes);
        Assert.Equal(0, completed);
        Assert.False(failed.PublishResult.Published);
        Assert.Equal(0, await ProjectionRowCountAsync(fixture));
        foreach (var scope in selected)
            Assert.Equal("failed", await ScopeStatusAsync(fixture, scope));

        await DropInsertFailureTriggerAsync(fixture);
        var retry = await builder.RefreshScopesAsync(scopes, options);

        Assert.Equal(0, retry.FailedScopes);
        Assert.Equal(selected.Count, retry.ScopeCount);
        Assert.True(retry.PublishResult.Published);
        foreach (var scope in selected)
            Assert.Equal("ready", await ScopeStatusAsync(fixture, scope));
    }

    private static async Task<IReadOnlyList<BandCurrentProjectionScopeKey>> PairTestScopesAsync(
        InMemoryMetaDatabase fixture)
    {
        var scopes = (await CreateBuilder(fixture).LoadCurrentScopesAsync()).ToList();
        // A combo scope without source rows and a song without any rows still
        // get a ready, empty scope state on both paths.
        scopes.Add(new BandCurrentProjectionScopeKey("song-000", "Band_Duets", "combo", "Solo_Vocals+Solo_PeripheralBass"));
        scopes.Add(new BandCurrentProjectionScopeKey("song-999", "Band_Trios", "overall", string.Empty));
        return scopes;
    }

    private static async Task SeedMixedPairsAsync(InMemoryMetaDatabase fixture)
    {
        var persistence = new BandLeaderboardPersistence(
            fixture.DataSource,
            Substitute.For<ILogger<BandLeaderboardPersistence>>());
        for (var songIndex = 0; songIndex < 5; songIndex++)
        {
            var songId = $"song-{songIndex:D3}";
            var duets = new List<BandLeaderboardEntry>();
            for (var teamIndex = 0; teamIndex < 14; teamIndex++)
            {
                // Pairs of teams tie on score; every third team also has a
                // second combo and every fourth a third, so the overall scope
                // has to choose among a team's combos.
                var score = 1_000_000 - teamIndex / 2 * 10;
                var endTime = $"2026-08-16T00:{teamIndex % 4:D2}:00Z";
                duets.Add(MixedEntry(songIndex, 2, teamIndex, "0:1", score, endTime));
                if (teamIndex % 3 == 0)
                    duets.Add(MixedEntry(songIndex, 2, teamIndex, "0:3", score + 5, endTime));
                if (teamIndex % 4 == 0)
                    duets.Add(MixedEntry(songIndex, 2, teamIndex, "1:3", score + 5, string.Empty));
            }
            persistence.UpsertBandEntries(songId, "Band_Duets", duets);

            if (songIndex < 3)
            {
                var trios = new List<BandLeaderboardEntry>();
                for (var teamIndex = 0; teamIndex < 9; teamIndex++)
                {
                    var score = 2_000_000 - teamIndex * 7;
                    trios.Add(MixedEntry(songIndex, 3, teamIndex, "0:1:3", score, "2026-08-17T01:00:00Z"));
                    if (teamIndex % 2 == 1)
                        trios.Add(MixedEntry(songIndex, 3, teamIndex, "0:1:2", score - 3, "2026-08-17T00:30:00Z"));
                }
                persistence.UpsertBandEntries(songId, "Band_Trios", trios);
            }
        }

        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE band_entries
            SET is_over_threshold = TRUE
            WHERE (band_type = 'Band_Duets' AND team_key LIKE '%-005-a%' AND instrument_combo = '0:1')
               OR (band_type = 'Band_Trios' AND team_key LIKE '%-002-a%')
            """;
        Assert.True(await command.ExecuteNonQueryAsync() > 0);
    }

    private static BandLeaderboardEntry MixedEntry(
        int songIndex,
        int memberCount,
        int teamIndex,
        string instrumentCombo,
        int score,
        string endTime)
    {
        var members = Enumerable.Range(0, memberCount)
            .Select(member => $"acct-{memberCount}-{songIndex:D3}-{teamIndex:D3}-{(char)('a' + member)}")
            .ToArray();
        var instruments = instrumentCombo.Split(':').Select(int.Parse).ToArray();
        return new BandLeaderboardEntry
        {
            TeamKey = string.Join(':', members.Order(StringComparer.Ordinal)),
            TeamMembers = members,
            InstrumentCombo = instrumentCombo,
            Score = score,
            Accuracy = 990_000 - teamIndex,
            IsFullCombo = teamIndex % 3 == 0,
            Stars = 5,
            Difficulty = 3,
            Season = 1,
            Rank = teamIndex + 1,
            Percentile = (teamIndex + 1d) / 100d,
            EndTime = endTime.Length == 0 ? null : endTime,
            Source = "test",
            MemberStats =
            [
                .. members.Select((account, index) => Member(index, account, instruments[index], teamIndex)),
            ],
        };
    }

    private static async Task<long> NonOverThresholdSourceRowsAsync(
        InMemoryMetaDatabase fixture,
        IReadOnlyCollection<(string SongId, string BandType)> pairs)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM band_entries
            WHERE NOT is_over_threshold
              AND (song_id || '/' || band_type) = ANY(@pairs)
            """;
        command.Parameters.AddWithValue(
            "pairs",
            pairs.Select(static pair => $"{pair.SongId}/{pair.BandType}").ToArray());
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static BandCurrentProjectionRebuildOptions
        ProductionOptions(
            bool useCandidate,
            bool skipUnchanged = true,
            int maxParallelScopes = 0,
            int publishParallelism = 0) =>
        new()
        {
            DisableSynchronousCommit = true,
            SkipUnchangedScopes = skipUnchanged,
            MaxParallelBandTypes = 2,
            MaxParallelScopes = maxParallelScopes,
            PublishParallelism = publishParallelism,
            CandidateCleanupBatchSize = 100_000,
            CandidateCleanupMaxBatches = 100,
            PublishOnSuccess = true,
            IncludeOverallScopes = true,
            IncludeComboScopes = true,
            UseBatchedMemberStatsAggregation =
                useCandidate,
        };

    private static BandCurrentProjectionBuilder CreateBuilder(
        InMemoryMetaDatabase fixture) =>
        new(
            fixture.DataSource,
            Substitute.For<
                ILogger<BandCurrentProjectionBuilder>>());

    private static async Task<JsonDocument> ExplainAsync(
        InMemoryMetaDatabase fixture,
        bool useCandidate)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "EXPLAIN (FORMAT JSON) " +
            BandCurrentProjectionBuilder
                .GetRebuildScopeSqlForTesting(useCandidate);
        command.Parameters.AddWithValue("songId", "song-000");
        command.Parameters.AddWithValue(
            "bandType",
            "Band_Duets");
        command.Parameters.AddWithValue(
            "rankingScope",
            "overall");
        command.Parameters.AddWithValue(
            "scopeComboId",
            string.Empty);
        command.Parameters.AddWithValue(
            "expectedMembers",
            2);
        command.Parameters.AddWithValue(
            "generation",
            1L);
        command.Parameters.AddWithValue(
            "now",
            DateTime.UtcNow);
        command.Parameters.AddWithValue(
            "publishOnSuccess",
            true);
        var json = Assert.IsType<string>(
            await command.ExecuteScalarAsync());
        return JsonDocument.Parse(json);
    }

    private static int CountRelationScans(
        JsonElement element,
        string relation)
    {
        var count = 0;
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(
                    "Relation Name",
                    out var name) &&
                string.Equals(
                    name.GetString(),
                    relation,
                    StringComparison.Ordinal))
            {
                count++;
            }
            foreach (var property in element.EnumerateObject())
                count += CountRelationScans(
                    property.Value,
                    relation);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
                count += CountRelationScans(
                    child,
                    relation);
        }
        return count;
    }

    private static IReadOnlyList<BandCurrentProjectionScopeKey> Seed(
        InMemoryMetaDatabase fixture,
        int songCount,
        int teamsPerSong)
    {
        var persistence = new BandLeaderboardPersistence(
            fixture.DataSource,
            Substitute.For<
                ILogger<BandLeaderboardPersistence>>());
        var scopes =
            new List<BandCurrentProjectionScopeKey>(
                songCount);
        for (var songIndex = 0;
             songIndex < songCount;
             songIndex++)
        {
            var songId = $"song-{songIndex:D3}";
            var entries =
                Enumerable.Range(0, teamsPerSong)
                    .Select(teamIndex =>
                        Entry(
                            songIndex,
                            teamIndex))
                    .ToArray();
            persistence.UpsertBandEntries(
                songId,
                "Band_Duets",
                entries);
            scopes.Add(
                new BandCurrentProjectionScopeKey(
                    songId,
                    "Band_Duets",
                    "overall",
                    string.Empty));
        }
        return scopes;
    }

    private static async Task RemoveMemberRowsAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM band_member_stats
            WHERE song_id = 'song-000'
              AND team_key =
                  'account-000-000-a:account-000-000-b'
              AND instrument_combo = '0:1'
              AND member_index = 1;

            DELETE FROM band_member_stats
            WHERE song_id = 'song-000'
              AND team_key =
                  'account-000-001-a:account-000-001-b'
              AND instrument_combo = '0:3';
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task NullMemberStatColumnsAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE band_member_stats
            SET instrument_id = NULL,
                score = NULL,
                accuracy = NULL,
                is_full_combo = NULL,
                stars = NULL,
                difficulty = NULL
            WHERE song_id = 'song-000'
              AND team_key =
                  'account-000-000-a:account-000-000-b'
              AND instrument_combo = '0:1'
              AND member_index = 0
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<MemberProjectionArrays>
        ReadMemberProjectionAsync(
            InMemoryMetaDatabase fixture,
            string teamKey)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT member_account_ids,
                   member_instrument_ids,
                   member_scores,
                   member_accuracies,
                   member_full_combos,
                   member_stars,
                   member_difficulties
            FROM current_band_leaderboard_entries
            WHERE song_id = 'song-000'
              AND band_type = 'Band_Duets'
              AND ranking_scope = 'overall'
              AND scope_combo_id = ''
              AND team_key = @teamKey
            ORDER BY projection_generation DESC
            LIMIT 1
            """;
        command.Parameters.AddWithValue("teamKey", teamKey);
        await using var reader =
            await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new MemberProjectionArrays(
            reader.GetFieldValue<string[]>(0),
            reader.GetFieldValue<int[]>(1),
            reader.GetFieldValue<int[]>(2),
            reader.GetFieldValue<int[]>(3),
            reader.GetFieldValue<int[]>(4),
            reader.GetFieldValue<int[]>(5),
            reader.GetFieldValue<int[]>(6));
    }

    private static void AssertMemberProjectionEqual(
        MemberProjectionArrays expected,
        MemberProjectionArrays actual)
    {
        Assert.Equal(expected.AccountIds, actual.AccountIds);
        Assert.Equal(
            expected.InstrumentIds,
            actual.InstrumentIds);
        Assert.Equal(expected.Scores, actual.Scores);
        Assert.Equal(expected.Accuracies, actual.Accuracies);
        Assert.Equal(expected.FullCombos, actual.FullCombos);
        Assert.Equal(expected.Stars, actual.Stars);
        Assert.Equal(
            expected.Difficulties,
            actual.Difficulties);
    }

    private static BandLeaderboardEntry Entry(
        int songIndex,
        int teamIndex)
    {
        var members = new[]
        {
            $"account-{songIndex:D3}-{teamIndex:D3}-a",
            $"account-{songIndex:D3}-{teamIndex:D3}-b",
        };
        return new BandLeaderboardEntry
        {
            TeamKey = string.Join(
                ':',
                members.Order(
                    StringComparer.Ordinal)),
            TeamMembers = members,
            InstrumentCombo = teamIndex % 2 == 0
                ? "0:1"
                : "0:3",
            Score = 1_000_000 - teamIndex,
            Accuracy = 990_000 - teamIndex,
            IsFullCombo = teamIndex % 3 == 0,
            Stars = 5,
            Difficulty = 3,
            Season = 1,
            Rank = teamIndex + 1,
            Percentile = (teamIndex + 1d) / 100d,
            EndTime =
                $"2026-08-16T00:{teamIndex % 60:D2}:00Z",
            Source = "test",
            MemberStats =
            [
                Member(0, members[0], 0, teamIndex),
                Member(1, members[1], 1, teamIndex),
            ],
        };
    }

    private static BandMemberStats Member(
        int index,
        string accountId,
        int instrumentId,
        int teamIndex) =>
        new()
        {
            MemberIndex = index,
            AccountId = accountId,
            InstrumentId = instrumentId,
            Score = 500_000 - teamIndex - index,
            Accuracy = 980_000 - teamIndex - index,
            IsFullCombo = (teamIndex + index) % 2 == 0,
            Stars = 5 - index,
            Difficulty = 3,
        };

    private static async Task PrimeAsync(
        InMemoryMetaDatabase fixture,
        IReadOnlyList<BandCurrentProjectionScopeKey> scopes)
    {
        var result = await CreateBuilder(fixture)
            .RefreshScopesAsync(
                scopes,
                ProductionOptions(
                    useCandidate: false,
                    skipUnchanged: false));
        Assert.True(result.PublishResult.Published);
    }

    private static async Task MarkSourceChangedAsync(
        InMemoryMetaDatabase fixture,
        IReadOnlyCollection<string> songIds)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE band_entries
            SET score = score + 100,
                last_updated_at = now() + interval '1 minute'
            WHERE song_id = ANY(@songIds)
            """;
        command.Parameters.AddWithValue(
            "songIds",
            songIds.ToArray());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> StateHashAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        var rows = new List<string>();
        await using (var projection =
                     connection.CreateCommand())
        {
            projection.CommandText = """
                SELECT jsonb_build_object(
                    'songId', song_id,
                    'bandType', band_type,
                    'rankingScope', ranking_scope,
                    'scopeComboId', scope_combo_id,
                    'teamKey', team_key,
                    'entryComboId', entry_combo_id,
                    'entryInstrumentCombo',
                        entry_instrument_combo,
                    'teamMembers', team_members,
                    'memberAccountIds', member_account_ids,
                    'memberInstrumentIds',
                        member_instrument_ids,
                    'memberScores', member_scores,
                    'memberAccuracies', member_accuracies,
                    'memberFullCombos', member_full_combos,
                    'memberStars', member_stars,
                    'memberDifficulties',
                        member_difficulties,
                    'score', score,
                    'accuracy', accuracy,
                    'isFullCombo', is_full_combo,
                    'stars', stars,
                    'difficulty', difficulty,
                    'season', season,
                    'rank', rank,
                    'totalEntries', total_entries,
                    'percentile', percentile,
                    'endTime', end_time
                )::TEXT
                FROM current_band_leaderboard_entries
                ORDER BY band_type,
                         ranking_scope,
                         scope_combo_id,
                         song_id,
                         rank,
                         team_key
                """;
            await using var reader =
                await projection.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0));
        }
        await using (var scopes = connection.CreateCommand())
        {
            scopes.CommandText = """
                SELECT jsonb_build_object(
                    'songId', song_id,
                    'bandType', band_type,
                    'rankingScope', ranking_scope,
                    'scopeComboId', scope_combo_id,
                    'rowCount', row_count,
                    'publishedRowCount', published_row_count,
                    'status', status
                )::TEXT
                FROM band_current_projection_scope
                ORDER BY band_type,
                         ranking_scope,
                         scope_combo_id,
                         song_id
                """;
            await using var reader =
                await scopes.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0));
        }
        await using (var state = connection.CreateCommand())
        {
            state.CommandText = """
                SELECT jsonb_build_object(
                    'rowCount', row_count,
                    'scopeCount', scope_count,
                    'failedScopeCount', failed_scope_count
                )::TEXT
                FROM band_current_projection_state
                WHERE id = TRUE
                """;
            var value = await state.ExecuteScalarAsync();
            if (value is string text)
                rows.Add(text);
        }
        return Convert.ToHexString(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(
                        string.Join('\n', rows))))
            .ToLowerInvariant();
    }

    private static async Task CreateInsertFailureTriggerAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE FUNCTION fst_test_fail_band_projection()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            BEGIN
                RAISE EXCEPTION 'injected projection failure';
            END;
            $$;

            CREATE TRIGGER fst_test_fail_band_projection
            BEFORE INSERT ON current_band_leaderboard_entries
            FOR EACH ROW
            EXECUTE FUNCTION fst_test_fail_band_projection();
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropInsertFailureTriggerAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TRIGGER fst_test_fail_band_projection
                ON current_band_leaderboard_entries;
            DROP FUNCTION fst_test_fail_band_projection();
            """;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ProjectionRowCountAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*)::BIGINT FROM current_band_leaderboard_entries";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync());
    }

    private static async Task WaitForStalledPublishAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        for (var attempt = 0; attempt < 300; attempt++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND pid <> pg_backend_pid()
                      AND wait_event = 'PgSleep'
                      AND query LIKE '%WITH Published AS%')
                """;
            if (await command.ExecuteScalarAsync() is true)
                return;
            await Task.Delay(100);
        }

        throw new TimeoutException("The per-song publish never reached the stalled scope flip.");
    }

    private static async Task TerminateStalledPublishBackendsAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH stalled AS (
                    SELECT pid
                    FROM pg_stat_activity
                    WHERE datname = current_database()
                      AND pid <> pg_backend_pid()
                      AND query LIKE '%WITH Published AS%'
                      AND state <> 'idle'
                )
                SELECT
                    COUNT(*)::INTEGER,
                    COALESCE(BOOL_AND(pg_terminate_backend(pid)), TRUE)
                FROM stalled;
                """;
            await using var reader = await command.ExecuteReaderAsync();
            await reader.ReadAsync();
            if (reader.GetInt32(0) == 0)
                return;
            await Task.Delay(100);
        }

        throw new TimeoutException(
            "Timed out waiting for cancelled per-song publish backends to exit.");
    }

    private static async Task<long> GlobalGenerationAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT current_generation FROM band_current_projection_state WHERE id = TRUE";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteSqlAsync(
        InMemoryMetaDatabase fixture,
        string sql)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<(long StateGeneration, long PublishedGeneration)>>
        ReadPublishGateObservationsAsync(
            InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT state_generation, published_generation FROM fst_test_publish_gate";
        var rows = new List<(long, long)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add((reader.GetInt64(0), reader.GetInt64(1)));
        return rows;
    }

    private static async Task<long> UnpublishedGenerationRowCountAsync(
        InMemoryMetaDatabase fixture)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)::BIGINT
            FROM current_band_leaderboard_entries projection
            LEFT JOIN band_current_projection_scope scope
              ON scope.song_id = projection.song_id
             AND scope.band_type = projection.band_type
             AND scope.ranking_scope = projection.ranking_scope
             AND scope.scope_combo_id = projection.scope_combo_id
            WHERE projection.projection_generation IS DISTINCT FROM scope.published_generation
            """;
        return Convert.ToInt64(
            await command.ExecuteScalarAsync());
    }

    private static async Task SetScopeStatusAsync(
        InMemoryMetaDatabase fixture,
        BandCurrentProjectionScopeKey scope,
        string status)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE band_current_projection_scope
            SET status = @status
            WHERE song_id = @songId
              AND band_type = @bandType
              AND ranking_scope = @rankingScope
              AND scope_combo_id = @scopeComboId
            """;
        command.Parameters.AddWithValue("status", status);
        command.Parameters.AddWithValue("songId", scope.SongId);
        command.Parameters.AddWithValue("bandType", scope.BandType);
        command.Parameters.AddWithValue("rankingScope", scope.RankingScope);
        command.Parameters.AddWithValue("scopeComboId", scope.ScopeComboId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> ScopeStatusAsync(
        InMemoryMetaDatabase fixture,
        BandCurrentProjectionScopeKey scope)
    {
        await using var connection =
            await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT status
            FROM band_current_projection_scope
            WHERE song_id = @songId
              AND band_type = @bandType
              AND ranking_scope = @rankingScope
              AND scope_combo_id = @scopeComboId
            """;
        command.Parameters.AddWithValue(
            "songId",
            scope.SongId);
        command.Parameters.AddWithValue(
            "bandType",
            scope.BandType);
        command.Parameters.AddWithValue(
            "rankingScope",
            scope.RankingScope);
        command.Parameters.AddWithValue(
            "scopeComboId",
            scope.ScopeComboId);
        return await command.ExecuteScalarAsync() as string;
    }

    private static int CountOccurrences(
        string source,
        string value)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(
                   value,
                   index,
                   StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static string NormalizeSql(string sql) =>
        Regex.Replace(
            sql,
            @"\s+",
            " ",
            RegexOptions.CultureInvariant)
        .Trim();

    private sealed record MemberProjectionArrays(
        string[] AccountIds,
        int[] InstrumentIds,
        int[] Scores,
        int[] Accuracies,
        int[] FullCombos,
        int[] Stars,
        int[] Difficulties);
}
