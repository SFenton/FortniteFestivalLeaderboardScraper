using System.Net;
using System.Text.Json;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Subjects;
using FSTService.Tests.Helpers;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Tests.Integration;

public sealed class OfflineSubjectParityTests
{
    [Fact]
    public async Task Published_player_cache_is_the_only_score_source_and_missing_is_building()
    {
        using var factory = new ApiEndpointIntegrationTests.FstWebApplicationFactory(useStoredProjectionRanks: false);
        var source = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var meta = factory.Services.GetRequiredService<MetaDatabase>();
        var global = factory.Services.GetRequiredService<GlobalLeaderboardPersistence>();
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, factory.Services.GetRequiredService<IOptions<JsonOptions>>(), factory.Services.GetRequiredService<PublicReadGateService>());
        var key = new OfflineSubjectKey(0, "0123456789abcdef0123456789abcdef");
        await OfflineSubjectSyncPostgresTests.Publication(source, 42);
        meta.RegisterUser("device", key.Id);
        var absent = builder.Build(key, CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.SourceNotPublished, absent.Status);
        var bytes = """{"accountId":"0123456789abcdef0123456789abcdef","displayName":"name","totalScores":1,"scores":[{"si":"song","ins":"01","sc":100,"acc":999,"fc":true,"st":5,"dif":2,"sn":0,"pct":-1,"rk":1,"te":10}]}"""u8.ToArray();
        using (meta.AcquirePublicationCacheBuildLease(42, true))
            meta.BulkSetCachedResponses([( $"player:{key.Id}:::", bytes, "etag")], 42);
        var result = builder.Build(key, CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.Built, result.Status);
        var scores = Assert.Single(result.Artifacts, x => x.Key == "p.scores");
        using var doc = JsonDocument.Parse(scores.Json);
        Assert.Equal(1, scores.Rows);
        Assert.Equal("name", doc.RootElement.GetProperty("doc").GetProperty("displayName").GetString());
        Assert.Equal(999000, doc.RootElement.GetProperty("cols").GetProperty("accuracy")[0].GetInt32());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("cols").GetProperty("percentile")[0].ValueKind);
        Assert.Contains(result.Artifacts, x => x.Key == "p.rankings");
        Assert.Contains(result.Artifacts, x => x.Key == "p.rank_history");
        Assert.Contains(result.Artifacts, x => x.Key == "p.bands");
        Assert.DoesNotContain(result.Artifacts, x => x.Key == "p.score_history");
    }

    [Fact]
    public async Task Band_song_rows_are_keyed_by_query_scope_and_keep_raw_accuracy()
    {
        using var factory = new ApiEndpointIntegrationTests.FstWebApplicationFactory(useStoredProjectionRanks: false);
        using var client = factory.CreateClient();
        var source = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var meta = factory.Services.GetRequiredService<MetaDatabase>();
        var global = factory.Services.GetRequiredService<GlobalLeaderboardPersistence>();
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, factory.Services.GetRequiredService<IOptions<JsonOptions>>(), factory.Services.GetRequiredService<PublicReadGateService>());
        var team = "0123456789abcdef0123456789abcdef:abcdefabcdefabcdefabcdefabcdefab";
        var id = BandIdentity.CreateBandId("Band_Duets", team);
        await OfflineSubjectSyncPostgresTests.Publication(source, 42);
        await SeedBand(source, team, id);
        var result = builder.Build(new(1, id), CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.Built, result.Status);
        var rows = Assert.Single(result.Artifacts, a => a.Key == "b.song_rows");
        using var doc = JsonDocument.Parse(rows.Json);
        var scopes = doc.RootElement.GetProperty("doc").GetProperty("scopes");
        Assert.Equal(987654, scopes.GetProperty("").GetProperty("entries")[0].GetProperty("accuracy").GetInt32());
        Assert.Equal(987654, scopes.GetProperty("Solo_Guitar+Solo_Bass").GetProperty("entries")[0].GetProperty("accuracy").GetInt32());
        Assert.Equal("Solo_Guitar+Solo_Guitar", scopes.GetProperty("Solo_Guitar+Solo_Bass").GetProperty("entries")[0].GetProperty("comboId").GetString());
        Assert.Equal(4, result.Artifacts.Length);
        foreach (var artifact in result.Artifacts)
        {
            using var wire = JsonDocument.Parse(artifact.Json);
            var payload = wire.RootElement.GetProperty("doc");
            Assert.Equal("Band_Duets", payload.GetProperty("bandType").GetString());
            Assert.Equal(team, payload.GetProperty("teamKey").GetString());
            Assert.Equal(2, payload.GetProperty("scopes").EnumerateObject().Count());
            foreach (var (key, combo) in new[] { ("", (string?)null), ("Solo_Guitar+Solo_Bass", "Solo_Guitar+Solo_Bass") })
            {
                var suffix = artifact.Key switch
                {
                    "b.profile" => "?rankBy=adjusted",
                    "b.song_rows" => "/song-rows",
                    "b.rank_history" => "/history",
                    "b.extremes" => "/songs",
                    _ => throw new InvalidOperationException(artifact.Key),
                };
                var path = $"/api/rankings/bands/Band_Duets/{Uri.EscapeDataString(team)}{suffix}";
                if (combo is not null) path += (suffix.StartsWith('?') ? "&" : "?") + "combo=" + Uri.EscapeDataString(combo);
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(await response.Content.ReadAsStringAsync(), payload.GetProperty("scopes").GetProperty(key).GetRawText());
            }
            if (artifact.Key == "b.profile")
                Assert.All(payload.GetProperty("scopes").EnumerateObject(), scope => Assert.Equal("adjusted", scope.Value.GetProperty("rankBy").GetString()));
        }
    }

    internal static async Task SeedBand(NpgsqlDataSource source, string team, string id)
    {
        await OfflineSubjectSyncPostgresTests.Execute(source, $"INSERT INTO registered_bands(source_id,band_type,team_key,band_id,registered_at) VALUES('source','Band_Duets','{team}','{id}',now())");
        var table = BandRankingStorageNames.QuoteIdentifier(BandRankingStorageNames.GetCurrentRankingTable("Band_Duets"));
        foreach (var (scope, combo) in new[] { ("overall", ""), ("combo", "Solo_Guitar+Solo_Bass") })
        {
            await OfflineSubjectSyncPostgresTests.Execute(source, $"INSERT INTO band_current_projection_scope(song_id,band_type,ranking_scope,scope_combo_id,projection_generation,published_generation,updated_at) VALUES('song','Band_Duets','{scope}','{combo}',1,1,now())");
            await OfflineSubjectSyncPostgresTests.Execute(source, $"INSERT INTO current_band_leaderboard_entries(song_id,band_type,ranking_scope,scope_combo_id,team_key,entry_combo_id,team_members,score,accuracy,rank,percentile,first_seen_at,last_updated_at,projection_generation,computed_at) VALUES('song','Band_Duets','{scope}','{combo}','{team}','Solo_Guitar+Solo_Guitar',ARRAY[]::text[],100,987654,1,0,now(),now(),1,now())");
            await OfflineSubjectSyncPostgresTests.Execute(source, $"INSERT INTO {table}(band_type,ranking_scope,combo_id,team_key,team_members,songs_played,total_charted_songs,coverage,raw_skill_rating,adjusted_skill_rating,adjusted_skill_rank,weighted_rating,weighted_rank,fc_rate,fc_rate_rank,total_score,total_score_rank,avg_accuracy,full_combo_count,avg_stars,best_rank,avg_rank) VALUES('Band_Duets','{scope}','{combo}','{team}',ARRAY['0123456789abcdef0123456789abcdef','abcdefabcdefabcdefabcdefabcdefab'],1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1)");
        }
    }

    [Fact]
    public async Task All_player_artifacts_match_live_routes_and_cached_documents()
    {
        using var factory = new ApiEndpointIntegrationTests.FstWebApplicationFactory(useStoredProjectionRanks: false);
        using var client = factory.CreateClient();
        var source = factory.Services.GetRequiredService<NpgsqlDataSource>();
        var meta = factory.Services.GetRequiredService<MetaDatabase>();
        var global = factory.Services.GetRequiredService<GlobalLeaderboardPersistence>();
        var key = new OfflineSubjectKey(0, "0123456789abcdef0123456789abcdef");
        await OfflineSubjectSyncPostgresTests.Publication(source, 42);
        meta.RegisterUser("device", key.Id);
        using (var missing = await client.GetAsync($"/api/player/{key.Id}"))
            Assert.Equal(HttpStatusCode.Accepted, missing.StatusCode);
        var builder = new OfflineSubjectArtifactBuilder(source, meta, global, factory.Services.GetRequiredService<IOptions<JsonOptions>>(), factory.Services.GetRequiredService<PublicReadGateService>());
        Assert.Equal(OfflineSubjectArtifactBuilder.SourceNotPublished, builder.Build(key, CancellationToken.None).Status);
        foreach (var instrument in ComboIds.CanonicalOrder)
        {
            using var db = new InstrumentDatabase(instrument, source, NullLogger<InstrumentDatabase>.Instance);
            db.UpsertEntries("song", [new() { AccountId = key.Id, Score = 100, Rank = 1 }]);
            db.ComputeSongStats();
            db.ComputeAccountRankings(1);
        }
        var scores = ComboIds.CanonicalOrder.Select((instrument, i) => new
        {
            si = "song-" + i, ins = (1 << i).ToString("X2"), sc = 100 + i, acc = i == 0 ? -1 : 900 + i,
            fc = i % 2 == 0, st = i == 0 ? -1 : 6, dif = i == 0 ? -1 : 3, sn = i == 0 ? 0 : 2,
            pct = i == 0 ? -1 : 0, rk = i + 1, te = 10, et = "end-" + i, lp = "last-" + i, ml = -1.5,
            vs = i == 0 ? null : new[] { new { sc = 1, acc = 998 } },
        }).ToArray();
        var player = JsonSerializer.SerializeToUtf8Bytes(new { accountId = key.Id, displayName = "name", totalScores = scores.Length, scores });
        var cache = new List<(string, byte[], string)> { ($"player:{key.Id}:::", player, "etag") };
        var history = JsonSerializer.SerializeToUtf8Bytes(new { accountId = key.Id, count = 1, history = new[] { new ScoreHistoryEntry { SongId = "song", Instrument = "Solo_Guitar", NewScore = 123 } } }, factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions);
        var rivals = """{"solo":[{"accountId":"rival"}],"bands":[]}"""u8.ToArray();
        cache.Add(($"history:v2:{key.Id}", history, "etag")); cache.Add(($"rivals-all:{key.Id}", rivals, "etag"));
        foreach (var instrument in ComboIds.CanonicalOrder)
            foreach (var method in LeaderboardRivalsCalculator.RankMethods)
                cache.Add(($"lb-rivals:{key.Id}:{instrument}:{method}", JsonSerializer.SerializeToUtf8Bytes(new { instrument, method, entries = new[] { "rival" } }), "etag"));
        using (meta.AcquirePublicationCacheBuildLease(42, true)) meta.BulkSetCachedResponses(cache, 42);
        var result = builder.Build(key, CancellationToken.None);
        Assert.Equal(OfflineSubjectArtifactBuilder.Built, result.Status);
        Assert.Equal(
            new[] { "p.band_song_scores", "p.bands", "p.rank_history", "p.rankings", "p.rivals_all", "p.rivals_lb", "p.score_history", "p.scores" },
            result.Artifacts.Select(a => a.Key).Order(StringComparer.Ordinal));
        using var live = await client.GetAsync($"/api/player/{key.Id}");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        var liveBody = await live.Content.ReadAsByteArrayAsync();
        Assert.Equal(player, liveBody);
        using var liveDoc = JsonDocument.Parse(liveBody);
        var scoreArtifact = Assert.Single(result.Artifacts, a => a.Key == "p.scores");
        using var scoreDoc = JsonDocument.Parse(scoreArtifact.Json);
        var cols = scoreDoc.RootElement.GetProperty("cols");
        var liveScores = liveDoc.RootElement.GetProperty("scores");
        Assert.Equal(liveScores.GetArrayLength(), scoreArtifact.Rows);
        for (var i = 0; i < scores.Length; i++)
        {
            var row = liveScores[i];
            Assert.Equal(row.GetProperty("si").GetString(), cols.GetProperty("songId")[i].GetString());
            Assert.Equal(i, cols.GetProperty("instrument")[i].GetInt32());
            Assert.Equal(i, cols.GetProperty("apiOrd")[i].GetInt32());
            Assert.Equal(row.GetProperty("sc").GetInt32(), cols.GetProperty("score")[i].GetInt32());
            Assert.Equal(row.GetProperty("acc").GetInt32() < 0 ? -1 : row.GetProperty("acc").GetInt32() * 1000, cols.GetProperty("accuracy")[i].GetInt32());
            Assert.Equal(PlayerScoresFstcEncoder.Flags(row), cols.GetProperty("fl")[i].GetInt32());
            Assert.Equal(row.GetProperty("sn").GetInt32(), cols.GetProperty("season")[i].GetInt32());
            Assert.Equal(row.GetProperty("rk").GetInt32(), cols.GetProperty("rank")[i].GetInt32());
            Assert.Equal(row.GetProperty("te").GetInt32(), cols.GetProperty("totalEntries")[i].GetInt32());
            if (i == 0) Assert.Equal(JsonValueKind.Null, cols.GetProperty("percentile")[i].ValueKind);
            else Assert.Equal(row.GetProperty("pct").GetInt32(), cols.GetProperty("percentile")[i].GetInt32());
            Assert.Equal(row.GetProperty("et").GetString(), cols.GetProperty("endTime")[i].GetString());
            Assert.Equal(row.GetProperty("lp").GetString(), cols.GetProperty("lastPlayedAt")[i].GetString());
            Assert.Equal(row.GetProperty("ml").GetDouble(), cols.GetProperty("minLeeway")[i].GetDouble());
            if (i == 0) Assert.Equal(JsonValueKind.Null, cols.GetProperty("validScores")[i].ValueKind);
            else Assert.Equal(row.GetProperty("vs").GetRawText(), cols.GetProperty("validScores")[i].GetString());
        }
        foreach (var name in new[] { "isValid", "validScore", "validAccuracy", "validIsFc", "validStars", "validRank", "validTotalEntries", "validLastPlayedAt" })
            Assert.All(cols.GetProperty(name).EnumerateArray(), value => Assert.Equal(JsonValueKind.Null, value.ValueKind));
        foreach (var artifact in result.Artifacts.Where(a => a.Key != "p.scores"))
        {
            using var wire = JsonDocument.Parse(artifact.Json);
            var doc = wire.RootElement.GetProperty("doc");
            switch (artifact.Key)
            {
                case "p.band_song_scores":
                    Assert.Empty(doc.GetProperty("songs").EnumerateObject());
                    break;
                case "p.rankings":
                case "p.rank_history":
                    Assert.Equal(9, doc.GetProperty("instruments").EnumerateObject().Count());
                    foreach (var instrument in ComboIds.CanonicalOrder)
                    {
                        var path = artifact.Key == "p.rankings" ? $"/api/rankings/{instrument}/{key.Id}" : $"/api/rankings/{instrument}/{key.Id}/history";
                        using var response = await client.GetAsync(path);
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        Assert.Equal(await response.Content.ReadAsStringAsync(), doc.GetProperty("instruments").GetProperty(instrument).GetRawText());
                    }
                    break;
                case "p.score_history":
                    Assert.Equal(System.Text.Encoding.UTF8.GetString(history), doc.GetRawText());
                    using (var response = await client.GetAsync($"/api/player/{key.Id}/history"))
                    { Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal(await response.Content.ReadAsStringAsync(), doc.GetRawText()); }
                    break;
                case "p.bands":
                    Assert.Equal(4, doc.GetProperty("groups").EnumerateObject().Count());
                    foreach (var group in new[] { "all", "duos", "trios", "quads" })
                    {
                        Assert.Equal(JsonSerializer.SerializeToElement(global.GetPlayerBandsList(key.Id, group, 1, null), factory.Services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions).GetRawText(), doc.GetProperty("groups").GetProperty(group).GetRawText());
                        using var response = await client.GetAsync($"/api/player/{key.Id}/bands?group={group}");
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        Assert.Equal(await response.Content.ReadAsStringAsync(), doc.GetProperty("groups").GetProperty(group).GetRawText());
                    }
                    break;
                case "p.rivals_all":
                    Assert.Equal(System.Text.Encoding.UTF8.GetString(rivals), doc.GetRawText());
                    using (var response = await client.GetAsync($"/api/player/{key.Id}/rivals/all"))
                    { Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Equal(await response.Content.ReadAsStringAsync(), doc.GetRawText()); }
                    break;
                case "p.rivals_lb":
                    Assert.Equal(9, doc.GetProperty("instruments").EnumerateObject().Count());
                    foreach (var instrument in ComboIds.CanonicalOrder)
                    {
                        Assert.Equal(5, doc.GetProperty("instruments").GetProperty(instrument).EnumerateObject().Count());
                        foreach (var method in LeaderboardRivalsCalculator.RankMethods)
                        {
                            Assert.Equal(method, doc.GetProperty("instruments").GetProperty(instrument).GetProperty(method).GetProperty("method").GetString());
                            using var response = await client.GetAsync($"/api/player/{key.Id}/leaderboard-rivals/{instrument}?rankBy={method}");
                            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                            Assert.Equal(await response.Content.ReadAsStringAsync(), doc.GetProperty("instruments").GetProperty(instrument).GetProperty(method).GetRawText());
                        }
                    }
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected player artifact: {artifact.Key}");
            }
        }
    }
}
