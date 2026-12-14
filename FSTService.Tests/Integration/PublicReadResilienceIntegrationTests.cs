using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FortniteFestival.Core.Models;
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
                "/api/player/cold-player/leaderboard-rivals/Solo_Guitar/cold-rival",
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

            using (var listResponse = await client.GetAsync(
                       "/api/player/cold-player/leaderboard-rivals/Solo_Guitar"))
            {
                Assert.Equal(
                    HttpStatusCode.ServiceUnavailable,
                    listResponse.StatusCode);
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

    [Fact]
    public async Task NormalFreezeServesSongRivalsPublishedSamplesAndLeaderboardRivalHeadToHead()
    {
        var client = _factory.CreateClient();
        var metaDb = _factory.Services
            .GetRequiredService<MetaDatabase>();
        var gate = _factory.Services
            .GetRequiredService<PublicReadGateService>();
        var persistence = _factory.Services
            .GetRequiredService<GlobalLeaderboardPersistence>();
        var projectionBuilder = _factory.Services
            .GetRequiredService<SoloCurrentProjectionBuilder>();

        var userId = $"resilience_rival_user_{Guid.NewGuid():N}";
        var rivalId = $"resilience_rival_peer_{Guid.NewGuid():N}";
        var db = persistence.GetOrCreateInstrumentDb("Solo_Guitar");
        db.UpsertEntries("res_lb_shared_close", new[]
        {
            new LeaderboardEntry { AccountId = userId, Score = 10_000, Accuracy = 95 },
            new LeaderboardEntry { AccountId = rivalId, Score = 10_500, Accuracy = 96 },
        });
        db.UpsertEntries("res_lb_shared_lead", new[]
        {
            new LeaderboardEntry { AccountId = userId, Score = 12_000, Accuracy = 99 },
            new LeaderboardEntry { AccountId = rivalId, Score = 9_000, Accuracy = 91 },
        });
        db.UpsertEntries("res_lb_rival_only", new[]
        {
            new LeaderboardEntry { AccountId = rivalId, Score = 11_000, Accuracy = 97 },
        });
        db.UpsertEntries("res_lb_user_only", new[]
        {
            new LeaderboardEntry { AccountId = userId, Score = 11_500, Accuracy = 98 },
        });
        db.RecomputeAllRanks();
        await projectionBuilder.EnsureSchemaAsync();
        await projectionBuilder.RebuildAllAsync(
            new SoloCurrentProjectionRebuildOptions { ClearExisting = true });

        // Publish those four solo scopes so BeginPublishedSoloReadScope() resolves them
        // strictly from the committed publication while public reads are frozen.
        var publishedScrapeId = metaDb.StartScrapeRun();
        metaDb.CompleteScrapeRun(
            publishedScrapeId,
            songsScraped: 4,
            totalEntries: 6,
            totalRequests: 4,
            totalBytes: 1024);

        var publishedSongs = new (string SongId, long RowCount)[]
        {
            ("res_lb_shared_close", 2),
            ("res_lb_shared_lead", 2),
            ("res_lb_rival_only", 1),
            ("res_lb_user_only", 1),
        };
        var ds = _factory.Services.GetRequiredService<NpgsqlDataSource>();
        int? previousPublishedScrapeId = null;
        await using (var conn = await ds.OpenConnectionAsync())
        {
            await using (var prevCmd = conn.CreateCommand())
            {
                prevCmd.CommandText =
                    "SELECT published_scrape_id FROM scrape_publication_state WHERE id = TRUE";
                var prevValue = await prevCmd.ExecuteScalarAsync();
                if (prevValue is int prevInt)
                    previousPublishedScrapeId = prevInt;
            }

            await using (var pubCmd = conn.CreateCommand())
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
                await pubCmd.ExecuteNonQueryAsync();
            }

            await using (var scopeCmd = conn.CreateCommand())
            {
                scopeCmd.CommandText = """
                    UPDATE solo_current_projection_scope
                    SET source_snapshot_id = @publishedScrapeId
                    WHERE instrument = 'Solo_Guitar'
                      AND song_id = ANY(@songIds)
                    """;
                scopeCmd.Parameters.AddWithValue("publishedScrapeId", (long)publishedScrapeId);
                scopeCmd.Parameters.AddWithValue(
                    "songIds",
                    publishedSongs.Select(s => s.SongId).ToArray());
                await scopeCmd.ExecuteNonQueryAsync();
            }

            foreach (var (songId, rowCount) in publishedSongs)
            {
                await using var srcCmd = conn.CreateCommand();
                srcCmd.CommandText = """
                    INSERT INTO leaderboard_published_scope_source (
                        published_scrape_id, song_id, instrument, scope_kind, source_kind,
                        source_snapshot_id, source_scrape_id, row_count, content_fingerprint,
                        coverage_fingerprint, reported_total_entries, reported_total_pages,
                        is_complete, created_at, validated_at)
                    VALUES (
                        @publishedScrapeId, @songId, 'Solo_Guitar', 'alltime', 'snapshot',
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
                srcCmd.Parameters.AddWithValue("rowCount", rowCount);
                await srcCmd.ExecuteNonQueryAsync();
            }
        }

        var publishedPayload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            accountId = userId,
            songs = new[] { "pub_nf_song_a", "pub_nf_song_b" },
            combos = new object[]
            {
                new
                {
                    combo = "03",
                    above = new object[]
                    {
                        new
                        {
                            accountId = rivalId,
                            displayName = "Normal Freeze Rival",
                            direction = "above",
                            sharedSongCount = 2,
                            aheadCount = 1,
                            behindCount = 1,
                            rivalScore = 10.0,
                            samples = new object[]
                            {
                                new { s = 0, i = "Solo_Guitar", ur = 10, rr = 8, us = 9000, rs = 9100 },
                                new { s = 1, i = "Solo_Bass", ur = 20, rr = 25, us = 5000, rs = 4900 },
                            },
                        },
                    },
                    below = Array.Empty<object>(),
                },
            },
        });
        metaDb.BulkSetCachedResponses(
        [
            (
                $"rivals-all:{userId}",
                publishedPayload,
                ResponseCacheService.ComputeETag(publishedPayload)),
        ]);

        var freezeScrapeId = metaDb.StartScrapeRun();
        metaDb.SetPublicReadFreeze(
            true,
            scrapeId: freezeScrapeId,
            reason: "scrape");
        gate.Invalidate();

        try
        {
            // 1. Song Rivals detail serves committed rivals-all samples during normal freeze (not 404).
            using (var detailResponse = await client.GetAsync(
                       $"/api/player/{userId}/rivals/03/{rivalId}?sort=closest&limit=0"))
            {
                Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
                var json = await detailResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("precomputed", json.GetProperty("source").GetString());
                Assert.Equal(2, json.GetProperty("totalSongs").GetInt32());
            }

            // 2. Song Rivals detail with includeGaps=true during normal freeze uses published samples + gaps (not 404).
            using (var gapsResponse = await client.GetAsync(
                       $"/api/player/{userId}/rivals/03/{rivalId}?sort=closest&limit=0&includeGaps=true"))
            {
                Assert.Equal(HttpStatusCode.OK, gapsResponse.StatusCode);
                var json = await gapsResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(2, json.GetProperty("totalSongs").GetInt32());
            }

            // 3. Leaderboard Rival detail computes head-to-head + gaps directly from published solo scores
            //    during normal freeze (without requiring account_rankings or returning 503).
            using (var lbDetailResponse = await client.GetAsync(
                       $"/api/player/{userId}/leaderboard-rivals/Solo_Guitar/{rivalId}?rankBy=totalscore&sort=they_lead"))
            {
                Assert.Equal(HttpStatusCode.OK, lbDetailResponse.StatusCode);
                var json = await lbDetailResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("Solo_Guitar", json.GetProperty("instrument").GetString());
                Assert.Equal("totalscore", json.GetProperty("rankBy").GetString());
                Assert.Equal(2, json.GetProperty("totalSongs").GetInt32());
                var songs = json.GetProperty("songs");
                Assert.Equal("res_lb_shared_close", songs[0].GetProperty("songId").GetString());
                Assert.Equal(-1, songs[0].GetProperty("rankDelta").GetInt32());
                Assert.Equal("res_lb_shared_lead", songs[1].GetProperty("songId").GetString());
                Assert.Equal(1, songs[1].GetProperty("rankDelta").GetInt32());
                Assert.Contains(
                    json.GetProperty("songsToCompete").EnumerateArray(),
                    g => g.GetProperty("songId").GetString() == "res_lb_rival_only");
                Assert.Contains(
                    json.GetProperty("yourExclusiveSongs").EnumerateArray(),
                    g => g.GetProperty("songId").GetString() == "res_lb_user_only");
            }
        }
        finally
        {
            metaDb.SetPublicReadFreeze(false);
            await using (var conn = await ds.OpenConnectionAsync())
            {
                await using var restoreCmd = conn.CreateCommand();
                restoreCmd.CommandText = """
                    UPDATE scrape_publication_state
                    SET published_scrape_id = @previousScrapeId,
                        updated_at = now()
                    WHERE id = TRUE;
                    DELETE FROM leaderboard_published_scope_source
                    WHERE published_scrape_id = @publishedScrapeId;
                    """;
                restoreCmd.Parameters.AddWithValue(
                    "previousScrapeId",
                    NpgsqlTypes.NpgsqlDbType.Integer,
                    previousPublishedScrapeId.HasValue
                        ? previousPublishedScrapeId.Value
                        : DBNull.Value);
                restoreCmd.Parameters.AddWithValue("publishedScrapeId", (long)publishedScrapeId);
                await restoreCmd.ExecuteNonQueryAsync();
            }
            gate.Invalidate();
        }

        // 4. Failed-candidate isolation still fails closed with 503 on uncached leaderboard-rival detail.
        var failedScrapeId = metaDb.StartScrapeRun();
        metaDb.FailScrapeRun(
            failedScrapeId,
            MetaDatabase.FailedCandidateReadIsolationFailurePhase,
            "test strict isolation for lb rival detail");
        gate.Invalidate();
        try
        {
            using var strictResponse = await client.GetAsync(
                $"/api/player/{userId}/leaderboard-rivals/Solo_Guitar/{rivalId}?rankBy=adjusted&sort=you_lead");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, strictResponse.StatusCode);
        }
        finally
        {
            var dataSource = _factory.Services.GetRequiredService<NpgsqlDataSource>();
            await using var conn = await dataSource.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM publication_generations WHERE scrape_id = @id;
                DELETE FROM scrape_log WHERE id = @id;
                """;
            cmd.Parameters.AddWithValue("id", failedScrapeId);
            await cmd.ExecuteNonQueryAsync();
            gate.Invalidate();
        }
    }
}
