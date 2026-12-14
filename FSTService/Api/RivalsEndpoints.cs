using System.Text.Json;
using FortniteFestival.Core.Models;
using FortniteFestival.Core.Services;
using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;

namespace FSTService.Api;

public static partial class ApiEndpoints
{
    public static void MapRivalsEndpoints(this WebApplication app)
    {
        // ─── Combo overview ────────────────────────────────────────

        app.MapGet("/api/player/{accountId}/rivals", (
            HttpContext httpContext,
            string accountId,
            IMetaDatabase metaDb,
            ScrapeTimePrecomputer precomputer,
            [FromKeyedServices("RivalsCache")] ResponseCacheService rivalsCache) =>
        {
            httpContext.Response.Headers.CacheControl = "public, max-age=300, stale-while-revalidate=600";

            // ── Check precomputed store first ──
            var precomputedKey = $"rivals-overview:{accountId}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, precomputer.TryGet(precomputedKey));
                if (result is not null) return result;
            }

            var cacheKey = $"overview:{accountId}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, rivalsCache.Get(cacheKey));
                if (result is not null) return result;
            }

            {
                var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(httpContext, rivalsCache);
                if (frozenMiss is not null) return frozenMiss;
            }

            var status = metaDb.GetRivalsStatus(accountId);
            var combos = metaDb.GetRivalCombos(accountId);

            var payload = new
            {
                accountId,
                computedAt = status?.CompletedAt,
                combos = combos.Select(c => new
                {
                    combo = c.InstrumentCombo,
                    aboveCount = c.AboveCount,
                    belowCount = c.BelowCount,
                }).ToList(),
            };
            var jsonOpts = httpContext.RequestServices
                .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
            var etag = rivalsCache.Set(cacheKey, jsonBytes);

            httpContext.Response.Headers.ETag = etag;
            return Results.Bytes(jsonBytes, "application/json");
        })
        .WithTags("Rivals")
        .RequireRateLimiting("public");

        // ─── Batch rivals data for suggestion generation ───────────
        // Registered before {combo} route to avoid "suggestions" matching as combo value.

        app.MapGet("/api/player/{accountId}/rivals/suggestions", (
            HttpContext httpContext,
            string accountId,
            string? combo,
            int? limit,
            IMetaDatabase metaDb,
            [FromKeyedServices("RivalsCache")] ResponseCacheService rivalsCache) =>
        {
            httpContext.Response.Headers.CacheControl = "public, max-age=300, stale-while-revalidate=600";

            var effectiveLimit = limit ?? 5;
            var effectiveCombo = !string.IsNullOrEmpty(combo)
                ? (ComboIds.NormalizeAnyComboParam(combo) ?? combo)
                : "";
            var cacheKey = $"suggestions:{accountId}:{effectiveCombo}:{effectiveLimit}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, rivalsCache.Get(cacheKey));
                if (result is not null) return result;
            }

            {
                var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(httpContext, rivalsCache);
                if (frozenMiss is not null) return frozenMiss;
            }

            var status = metaDb.GetRivalsStatus(accountId);

            // Determine which combos to query
            var combosToQuery = new List<string>();
            if (!string.IsNullOrEmpty(effectiveCombo))
            {
                combosToQuery.Add(effectiveCombo);
            }
            else
            {
                // No combo specified — use all available combos
                var allCombos = metaDb.GetRivalCombos(accountId);
                combosToQuery.AddRange(allCombos.Select(c => c.InstrumentCombo));
            }

            // Gather top N rivals per direction across all requested combos
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var aboveRivals = new List<UserRivalRow>();
            var belowRivals = new List<UserRivalRow>();

            foreach (var c in combosToQuery)
            {
                foreach (var r in metaDb.GetUserRivals(accountId, c, "above"))
                {
                    if (seen.Add(r.RivalAccountId + ":above"))
                        aboveRivals.Add(r);
                }
                foreach (var r in metaDb.GetUserRivals(accountId, c, "below"))
                {
                    if (seen.Add(r.RivalAccountId + ":below"))
                        belowRivals.Add(r);
                }
            }

            // Take top N per direction (sorted by RivalScore descending)
            var topAbove = aboveRivals.OrderByDescending(r => r.RivalScore).Take(effectiveLimit).ToList();
            var topBelow = belowRivals.OrderByDescending(r => r.RivalScore).Take(effectiveLimit).ToList();
            var allRivals = topAbove.Concat(topBelow).ToList();

            if (allRivals.Count == 0)
                return Results.NotFound(new { error = "No rivals found." });

            // Bulk name resolution
            var rivalIds = allRivals.Select(r => r.RivalAccountId).Distinct().ToList();
            var names = metaDb.GetDisplayNames(rivalIds);

            // Parse combo(s) into instrument list for sample fetching
            var instrumentSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in combosToQuery)
            {
                if (ComboIds.IsProDrumsFamilyScope(c))
                    foreach (var i in ComboIds.ProDrumsFamilyInstruments) instrumentSet.Add(i);
                else if (c.Contains('+'))
                    foreach (var i in c.Split('+')) instrumentSet.Add(i);
                else if (c.Length <= 3 && int.TryParse(c, System.Globalization.NumberStyles.HexNumber, null, out _))
                    foreach (var i in ComboIds.ToInstruments(c)) instrumentSet.Add(i);
                else
                    instrumentSet.Add(c);
            }

            // Build entries with song samples
            var entries = allRivals.Select(r =>
            {
                var songs = new List<RivalSongSampleRow>();
                foreach (var inst in instrumentSet)
                    songs.AddRange(metaDb.GetRivalSongSamples(accountId, r.RivalAccountId, inst));

                return new
                {
                    accountId = r.RivalAccountId,
                    displayName = names.GetValueOrDefault(r.RivalAccountId),
                    direction = r.Direction,
                    sharedSongCount = r.SharedSongCount,
                    aheadCount = r.AheadCount,
                    behindCount = r.BehindCount,
                    songs = songs.Select(s => new
                    {
                        s.SongId,
                        s.Instrument,
                        s.UserRank,
                        s.RivalRank,
                        s.RankDelta,
                        s.UserScore,
                        s.RivalScore,
                    }).ToList(),
                };
            }).ToList();

            var payload = new
            {
                accountId,
                combo = effectiveCombo,
                computedAt = status?.CompletedAt,
                rivals = entries,
            };
            var jsonOpts = httpContext.RequestServices
                .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
            var etag = rivalsCache.Set(cacheKey, jsonBytes);

            httpContext.Response.Headers.ETag = etag;
            return Results.Bytes(jsonBytes, "application/json");
        })
        .WithTags("Rivals")
        .RequireRateLimiting("public");

        // ─── Batch: all combos in one call ─────────────────────────
        // Registered before {combo} to avoid "all" matching as a combo value.

        app.MapGet("/api/player/{accountId}/rivals/all", (
            HttpContext httpContext,
            string accountId,
            IMetaDatabase metaDb,
            ScrapeTimePrecomputer precomputer,
            [FromKeyedServices("RivalsCache")] ResponseCacheService rivalsCache) =>
        {
            httpContext.Response.Headers.CacheControl = "public, max-age=300, stale-while-revalidate=600";

            // ── Check precomputed store first ──
            var precomputedKey = $"rivals-all:{accountId}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, precomputer.TryGet(precomputedKey));
                if (result is not null) return result;
            }

            var cacheKey = $"all:{accountId}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, rivalsCache.Get(cacheKey));
                if (result is not null) return result;
            }

            {
                var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(httpContext, rivalsCache);
                if (frozenMiss is not null) return frozenMiss;
            }

            var combos = metaDb.GetRivalCombos(accountId);
            if (combos.Count == 0)
                return Results.NotFound(new { error = "No rivals found." });

            var allRivalIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var comboData = new Dictionary<string, (List<UserRivalRow> Above, List<UserRivalRow> Below)>();

            foreach (var c in combos)
            {
                var above = metaDb.GetUserRivals(accountId, c.InstrumentCombo, "above");
                var below = metaDb.GetUserRivals(accountId, c.InstrumentCombo, "below");
                comboData[c.InstrumentCombo] = (above, below);
                foreach (var r in above) allRivalIds.Add(r.RivalAccountId);
                foreach (var r in below) allRivalIds.Add(r.RivalAccountId);
            }

            var names = metaDb.GetDisplayNames(allRivalIds);

            var payload = new
            {
                accountId,
                combos = comboData.Select(kv => new
                {
                    combo = kv.Key,
                    above = kv.Value.Above.Select(r => MapRivalSummary(r, names)),
                    below = kv.Value.Below.Select(r => MapRivalSummary(r, names)),
                }).ToList(),
            };

            var jsonOpts = httpContext.RequestServices
                .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
            var etag = rivalsCache.Set(cacheKey, jsonBytes);

            httpContext.Response.Headers.ETag = etag;
            return Results.Bytes(jsonBytes, "application/json");
        })
        .WithTags("Rivals")
        .RequireRateLimiting("public");

        // ─── Diagnostics (admin only) ──────────────────────────────
        // Registered before {combo} route to avoid "diagnostics" matching as combo value.

        app.MapGet("/api/player/{accountId}/rivals/diagnostics", (
            string accountId,
            IMetaDatabase metaDb,
            RivalsCalculator rivalsCalculator) =>
        {
            var status = metaDb.GetRivalsStatus(accountId);
            var combos = metaDb.GetRivalCombos(accountId);
            var diagnostics = rivalsCalculator.GetDiagnostics(accountId);

            return Results.Ok(new
            {
                accountId,
                rivalsStatus = status is null ? null : new
                {
                    status.Status,
                    status.CombosComputed,
                    status.TotalCombosToCompute,
                    status.RivalsFound,
                    status.StartedAt,
                    status.CompletedAt,
                    status.ErrorMessage,
                },
                combosStored = combos.Select(c => new
                {
                    c.InstrumentCombo,
                    c.AboveCount,
                    c.BelowCount,
                }).ToList(),
                instruments = diagnostics.Instruments.Select(i => new
                {
                    i.Instrument,
                    i.TotalSongs,
                    i.MeetsMinimum,
                    i.RankedSongs,
                    i.CandidateCount,
                    rankBreakdown = new
                    {
                        i.BothZero,
                        i.RankOnly,
                        i.ApiRankOnly,
                        i.BothSet,
                        i.Mismatch,
                    },
                    thresholdCounts = new
                    {
                        above = new
                        {
                            i.AboveThresholdCounts.AtLeastFive,
                            i.AboveThresholdCounts.AtLeastFour,
                            i.AboveThresholdCounts.AtLeastThree,
                            i.AboveThresholdCounts.AtLeastTwo,
                            i.AboveThresholdCounts.AtLeastOne,
                        },
                        below = new
                        {
                            i.BelowThresholdCounts.AtLeastFive,
                            i.BelowThresholdCounts.AtLeastFour,
                            i.BelowThresholdCounts.AtLeastThree,
                            i.BelowThresholdCounts.AtLeastTwo,
                            i.BelowThresholdCounts.AtLeastOne,
                        },
                    },
                    selectionPreview = i.SelectionPreview is null ? null : new
                    {
                        i.SelectionPreview.AboveSelected,
                        i.SelectionPreview.BelowSelected,
                        i.SelectionPreview.LoosestThresholdUsedAbove,
                        i.SelectionPreview.LoosestThresholdUsedBelow,
                    },
                    probe = i.Probe is null ? null : new
                    {
                        i.Probe.SongId,
                        i.Probe.EffectiveRank,
                        i.Probe.Rank,
                        i.Probe.ApiRank,
                        i.Probe.RangeLo,
                        i.Probe.RangeHi,
                        i.Probe.NeighborsFound,
                    },
                    sampleEntries = i.SampleEntries,
                }).ToList(),
            });
        })
        .WithTags("Rivals")
        .RequireRateLimiting("protected")
        .RequireAuthorization();

        // ─── Rival list for a specific combo ───────────────────────

        app.MapGet("/api/player/{accountId}/rivals/{combo}", (
            HttpContext httpContext,
            string accountId,
            string combo,
            IMetaDatabase metaDb,
            ScrapeTimePrecomputer precomputer,
            [FromKeyedServices("RivalsCache")] ResponseCacheService rivalsCache) =>
        {
            httpContext.Response.Headers.CacheControl = "public, max-age=300, stale-while-revalidate=600";

            var resolvedCombo = TryResolveRivalCombo(combo);
            if (resolvedCombo is null)
                return Results.BadRequest(new { error = $"Invalid combo: {combo}" });
            combo = resolvedCombo.Value.CanonicalCombo;

            {
                var result = CacheHelper.ServeIfCached(
                    httpContext,
                    precomputer.TryGet($"rivals-list:{accountId}:{combo}"));
                if (result is not null) return result;
            }

            var cacheKey = $"list:{accountId}:{combo}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, rivalsCache.Get(cacheKey));
                if (result is not null) return result;
            }

            {
                var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(httpContext, rivalsCache);
                if (frozenMiss is not null) return frozenMiss;
            }

            var above = metaDb.GetUserRivals(accountId, combo, "above");
            var below = metaDb.GetUserRivals(accountId, combo, "below");

            if (above.Count == 0 && below.Count == 0)
                return Results.NotFound(new { error = "No rivals found for this combo." });

            var rivalIds = above.Concat(below).Select(r => r.RivalAccountId).Distinct().ToList();
            var names = metaDb.GetDisplayNames(rivalIds);

            var payload = new
            {
                combo,
                above = above.Select(r => MapRivalSummary(r, names)),
                below = below.Select(r => MapRivalSummary(r, names)),
            };
            var jsonOpts = httpContext.RequestServices
                .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
            var etag = rivalsCache.Set(cacheKey, jsonBytes);

            httpContext.Response.Headers.ETag = etag;
            return Results.Bytes(jsonBytes, "application/json");
        })
        .WithTags("Rivals")
        .RequireRateLimiting("public");

        // ─── Detailed comparison with a rival for a combo (paginated) ──

        app.MapGet("/api/player/{accountId}/rivals/{combo}/{rivalId}", (
            HttpContext httpContext,
            string accountId,
            string combo,
            string rivalId,
            int? limit,
            int? offset,
            string? sort,
            bool? allowLiveFallback,
            bool? includeGaps,
            IMetaDatabase metaDb,
            FestivalService festivalService,
            RivalsCalculator rivalsCalculator,
            ScrapeTimePrecomputer precomputer,
            [FromKeyedServices("RivalsCache")] ResponseCacheService rivalsCache) =>
        {
            httpContext.Response.Headers.CacheControl = "public, max-age=120, stale-while-revalidate=300";

            var resolvedCombo = TryResolveRivalCombo(combo);
            if (resolvedCombo is null)
                return Results.BadRequest(new { error = $"Invalid combo: {combo}" });

            combo = resolvedCombo.Value.CanonicalCombo;
            var instruments = resolvedCombo.Value.Instruments;

            var effectiveLimit = limit ?? 50;
            var effectiveOffset = offset ?? 0;
            var sortMode = sort?.ToLowerInvariant() ?? "closest";
            var liveFallbackAllowed = allowLiveFallback == true;
            var liveGapsRequested = includeGaps == true;
            var cacheKey = $"detail:{accountId}:{combo}:{rivalId}:{effectiveLimit}:{effectiveOffset}:{sortMode}:live={liveFallbackAllowed}:gaps={liveGapsRequested}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, rivalsCache.Get(cacheKey));
                if (result is not null) return result;
            }

            if (rivalsCache.IsFrozen
                && !liveGapsRequested
                && (rivalsCache.RequiresCachedReads || !liveFallbackAllowed))
            {
                var published = TryServePublishedRivalDetail(
                    httpContext,
                    precomputer,
                    festivalService,
                    accountId,
                    rivalId,
                    resolvedCombo.Value,
                    effectiveLimit,
                    effectiveOffset,
                    sortMode,
                    liveFallbackAllowed);
                if (published is not null) return published;
            }

            {
                var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(httpContext, rivalsCache);
                if (frozenMiss is not null) return frozenMiss;
            }

            var allSamples = new List<RivalSongSampleRow>();
            var usedLiveComputation = false;
            var usePublishedReadScope = rivalsCache.IsFrozen;
            string? publishedRivalName = null;
            var hasPublishedRival = false;
            if (usePublishedReadScope
                && TryReadPublishedRivalSamples(
                    precomputer,
                    accountId,
                    rivalId,
                    resolvedCombo.Value,
                    out publishedRivalName,
                    out var publishedSamples))
            {
                hasPublishedRival = true;
                allSamples.AddRange(publishedSamples);
            }

            if (resolvedCombo.Value.IsProDrumsFamilyScope)
            {
                if (!usePublishedReadScope)
                {
                    foreach (var inst in instruments)
                        allSamples.AddRange(metaDb.GetRivalSongSamples(accountId, rivalId, inst));
                }

                if (allSamples.Count == 0 && liveFallbackAllowed)
                {
                    var direct = usePublishedReadScope
                        ? rivalsCalculator.ComputeDirectProDrumsFamilySongSamplesFromPublished(accountId, rivalId)
                        : rivalsCalculator.ComputeDirectProDrumsFamilySongSamples(accountId, rivalId);
                    allSamples.AddRange(direct);
                    usedLiveComputation = direct.Count > 0;
                }
            }
            else
            {
                var missingSampleInstruments = new List<string>();
                if (usePublishedReadScope)
                {
                    if (hasPublishedRival)
                    {
                        var coveredInstruments = allSamples
                            .Select(static s => s.Instrument)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var inst in instruments)
                        {
                            if (!coveredInstruments.Contains(inst))
                                missingSampleInstruments.Add(inst);
                        }
                    }
                    else
                    {
                        missingSampleInstruments.AddRange(instruments);
                    }
                }
                else
                {
                    foreach (var inst in instruments)
                    {
                        var storedSamples = metaDb.GetRivalSongSamples(accountId, rivalId, inst);
                        if (storedSamples.Count == 0)
                            missingSampleInstruments.Add(inst);
                        else
                            allSamples.AddRange(storedSamples);
                    }
                }

                if (missingSampleInstruments.Count > 0 && liveFallbackAllowed)
                {
                    var direct = usePublishedReadScope
                        ? rivalsCalculator.ComputeDirectSongSamplesFromPublished(accountId, rivalId, missingSampleInstruments)
                        : rivalsCalculator.ComputeDirectSongSamples(accountId, rivalId, missingSampleInstruments);
                    allSamples.AddRange(direct);
                    usedLiveComputation = direct.Count > 0;
                }
            }

            if (allSamples.Count == 0)
                return RivalDetailNotPrecomputed();

            var songLookup = BuildRivalSongLookup(festivalService);
            var rivalName = publishedRivalName ?? metaDb.GetDisplayName(rivalId);

            IReadOnlyList<object> songsToCompete = Array.Empty<object>();
            IReadOnlyList<object> yourExclusiveSongs = Array.Empty<object>();
            if (liveGapsRequested)
            {
                var gaps = resolvedCombo.Value.IsProDrumsFamilyScope
                    ? (usePublishedReadScope
                        ? rivalsCalculator.ComputeProDrumsFamilySongGapsFromPublished(accountId, rivalId)
                        : rivalsCalculator.ComputeProDrumsFamilySongGaps(accountId, rivalId))
                    : (usePublishedReadScope
                        ? rivalsCalculator.ComputeSongGapsFromPublished(accountId, rivalId, instruments)
                        : rivalsCalculator.ComputeSongGaps(accountId, rivalId, instruments));

                songsToCompete = gaps.SongsToCompete.Select(g =>
                {
                    songLookup.TryGetValue(g.SongId, out var song);
                    return (object)new
                    {
                        g.SongId,
                        title = song?.track?.tt,
                        artist = song?.track?.an,
                        g.Instrument,
                        g.Score,
                        g.Rank,
                    };
                }).ToList();

                yourExclusiveSongs = gaps.YourExclusives.Select(g =>
                {
                    songLookup.TryGetValue(g.SongId, out var song);
                    return (object)new
                    {
                        g.SongId,
                        title = song?.track?.tt,
                        artist = song?.track?.an,
                        g.Instrument,
                        g.Score,
                        g.Rank,
                    };
                }).ToList();

                usedLiveComputation = true;
            }

            var jsonBytes = SerializeRivalDetail(
                httpContext,
                rivalId,
                rivalName,
                combo,
                usedLiveComputation ? "live" : "precomputed",
                allSamples,
                effectiveLimit,
                effectiveOffset,
                sortMode,
                songLookup,
                songsToCompete,
                yourExclusiveSongs);
            var etag = rivalsCache.Set(cacheKey, jsonBytes);

            httpContext.Response.Headers.ETag = etag;
            return Results.Bytes(jsonBytes, "application/json");
        })
        .WithTags("Rivals")
        .RequireRateLimiting("public");

        // ─── Per-instrument songs for a rival (no combo context) ───

        app.MapGet("/api/player/{accountId}/rivals/{rivalId}/songs/{instrument}", (
            HttpContext httpContext,
            string accountId,
            string rivalId,
            string instrument,
            int? limit,
            int? offset,
            string? sort,
            IMetaDatabase metaDb,
            FestivalService festivalService,
            [FromKeyedServices("RivalsCache")] ResponseCacheService rivalsCache) =>
        {
            httpContext.Response.Headers.CacheControl = "public, max-age=120, stale-while-revalidate=300";

            var effectiveLimit = limit ?? 50;
            var effectiveOffset = offset ?? 0;
            var sortMode = sort?.ToLowerInvariant() ?? "closest";
            var cacheKey = $"songs:{accountId}:{rivalId}:{instrument}:{effectiveLimit}:{effectiveOffset}:{sortMode}";
            {
                var result = CacheHelper.ServeIfCached(httpContext, rivalsCache.Get(cacheKey));
                if (result is not null) return result;
            }

            {
                var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(httpContext, rivalsCache);
                if (frozenMiss is not null) return frozenMiss;
            }

            var samples = metaDb.GetRivalSongSamples(accountId, rivalId, instrument);
            if (samples.Count == 0)
                return Results.NotFound(new { error = "No song data for this rival on this instrument." });

            IEnumerable<RivalSongSampleRow> sorted = sortMode switch
            {
                "they_lead" => samples.OrderBy(s => s.RankDelta),
                "you_lead" => samples.OrderByDescending(s => s.RankDelta),
                _ => samples.OrderBy(s => Math.Abs(s.RankDelta)),
            };

            var total = samples.Count;
            var page = effectiveLimit == 0
                ? sorted.Skip(effectiveOffset).ToList()
                : sorted.Skip(effectiveOffset).Take(effectiveLimit).ToList();

            var songLookup = festivalService.Songs
                .Where(s => s.track?.su is not null)
                .ToDictionary(s => s.track.su, StringComparer.OrdinalIgnoreCase);
            var rivalName = metaDb.GetDisplayName(rivalId);

            var payload = new
            {
                rival = new { accountId = rivalId, displayName = rivalName },
                instrument,
                totalSongs = total,
                offset = effectiveOffset,
                limit = effectiveLimit,
                sort = sortMode,
                songs = page.Select(s =>
                {
                    songLookup.TryGetValue(s.SongId, out var song);
                    return new
                    {
                        s.SongId,
                        title = song?.track?.tt,
                        artist = song?.track?.an,
                        s.UserRank,
                        s.RivalRank,
                        s.RankDelta,
                        s.UserScore,
                        s.RivalScore,
                    };
                }).ToList(),
            };
            var jsonOpts = httpContext.RequestServices
                .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
                .Value.SerializerOptions;
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
            var etag = rivalsCache.Set(cacheKey, jsonBytes);

            httpContext.Response.Headers.ETag = etag;
            return Results.Bytes(jsonBytes, "application/json");
        })
        .WithTags("Rivals")
        .RequireRateLimiting("public");

        // ─── Force recomputation ───────────────────────────────────

        app.MapPost("/api/player/{accountId}/rivals/recompute", (
            string accountId,
            IMetaDatabase metaDb,
            RivalsOrchestrator rivalsOrchestrator,
            ScrapeTimePrecomputer precomputer) =>
        {
            metaDb.QueueRivalsRecompute(accountId);
            precomputer.PrecomputeUser(accountId);
            return Results.Ok(new { accountId, status = "pending_publication" });
        })
        .WithTags("Rivals")
        .RequireRateLimiting("protected")
        .RequireAuthorization();
    }

    private static bool TryReadPublishedRivalSamples(
        ScrapeTimePrecomputer precomputer,
        string accountId,
        string rivalId,
        ResolvedRivalCombo resolvedCombo,
        out string? displayName,
        out List<RivalSongSampleRow> samples)
    {
        displayName = null;
        samples = [];
        var rivalsAll = precomputer.TryGet($"rivals-all:{accountId}");
        if (rivalsAll is null)
            return false;

        var rival = PublishedRivalSamples.TryRead(rivalsAll.Value, accountId, rivalId);
        if (rival is null)
            return false;

        displayName = rival.DisplayName;
        foreach (var instrument in resolvedCombo.Instruments)
        {
            samples.AddRange(rival.Samples.Where(s =>
                string.Equals(s.Instrument, instrument, StringComparison.OrdinalIgnoreCase)));
        }

        return true;
    }

    /// <summary>
    /// Serves a frozen-read rival detail from the published <c>rivals-all</c>
    /// precompute. Returns null when that payload cannot answer the request, so
    /// the caller keeps the fail-closed 503.
    /// </summary>
    private static IResult? TryServePublishedRivalDetail(
        HttpContext httpContext,
        ScrapeTimePrecomputer precomputer,
        FestivalService festivalService,
        string accountId,
        string rivalId,
        ResolvedRivalCombo resolvedCombo,
        int limit,
        int offset,
        string sortMode,
        bool liveFallbackAllowed)
    {
        if (!TryReadPublishedRivalSamples(
                precomputer,
                accountId,
                rivalId,
                resolvedCombo,
                out var displayName,
                out var samples))
        {
            return null;
        }

        if (samples.Count == 0)
            return liveFallbackAllowed ? null : RivalDetailNotPrecomputed();

        var jsonBytes = SerializeRivalDetail(
            httpContext,
            rivalId,
            displayName,
            resolvedCombo.CanonicalCombo,
            "precomputed",
            samples,
            limit,
            offset,
            sortMode,
            BuildRivalSongLookup(festivalService),
            Array.Empty<object>(),
            Array.Empty<object>());
        return CacheHelper.ServeIfCached(
            httpContext,
            (jsonBytes, ResponseCacheService.ComputeETag(jsonBytes)));
    }

    private static IResult RivalDetailNotPrecomputed()
        => Results.NotFound(new { error = "No precomputed song data for this rival.", reason = "not_precomputed" });

    private static Dictionary<string, FortniteFestival.Core.Song> BuildRivalSongLookup(FestivalService festivalService)
        => festivalService.Songs
            .Where(s => s.track?.su is not null)
            .ToDictionary(s => s.track.su, StringComparer.OrdinalIgnoreCase);

    private static byte[] SerializeRivalDetail(
        HttpContext httpContext,
        string rivalId,
        string? rivalName,
        string combo,
        string source,
        List<RivalSongSampleRow> samples,
        int limit,
        int offset,
        string sortMode,
        Dictionary<string, FortniteFestival.Core.Song> songLookup,
        IReadOnlyList<object> songsToCompete,
        IReadOnlyList<object> yourExclusiveSongs)
    {
        IEnumerable<RivalSongSampleRow> sorted = sortMode switch
        {
            "they_lead" => samples.OrderBy(s => s.RankDelta),
            "you_lead" => samples.OrderByDescending(s => s.RankDelta),
            _ => samples.OrderBy(s => Math.Abs(s.RankDelta)),
        };

        // limit=0 means all
        var page = limit == 0
            ? sorted.Skip(offset).ToList()
            : sorted.Skip(offset).Take(limit).ToList();

        var payload = new
        {
            rival = new { accountId = rivalId, displayName = rivalName },
            combo,
            source,
            totalSongs = samples.Count,
            offset,
            limit,
            sort = sortMode,
            songs = page.Select(s =>
            {
                songLookup.TryGetValue(s.SongId, out var song);
                return new
                {
                    s.SongId,
                    title = song?.track?.tt,
                    artist = song?.track?.an,
                    s.Instrument,
                    s.UserInstrument,
                    s.RivalInstrument,
                    s.UserRank,
                    s.RivalRank,
                    s.RankDelta,
                    s.UserScore,
                    s.RivalScore,
                };
            }).ToList(),
            songsToCompete,
            yourExclusiveSongs,
        };
        var jsonOpts = httpContext.RequestServices
            .GetRequiredService<IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>()
            .Value.SerializerOptions;
        return JsonSerializer.SerializeToUtf8Bytes(payload, jsonOpts);
    }

    private static object MapRivalSummary(UserRivalRow r, Dictionary<string, string> names)
    {
        return new
        {
            accountId = r.RivalAccountId,
            displayName = names.GetValueOrDefault(r.RivalAccountId),
            rivalScore = r.RivalScore,
            sharedSongCount = r.SharedSongCount,
            aheadCount = r.AheadCount,
            behindCount = r.BehindCount,
            avgSignedDelta = r.AvgSignedDelta,
        };
    }

    internal static ResolvedRivalCombo? TryResolveRivalCombo(string? combo)
    {
        var normalizedCombo = ComboIds.NormalizeSupportedRivalComboParam(combo);
        if (normalizedCombo is null)
            return null;

        if (ComboIds.IsProDrumsFamilyScope(normalizedCombo))
        {
            return new ResolvedRivalCombo(
                normalizedCombo,
                ComboIds.ProDrumsFamilyInstruments.ToArray(),
                IsProDrumsFamilyScope: true);
        }

        return new ResolvedRivalCombo(normalizedCombo, ComboIds.ToInstruments(normalizedCombo).ToArray(), false);
    }

    internal readonly record struct ResolvedRivalCombo(
        string CanonicalCombo,
        string[] Instruments,
        bool IsProDrumsFamilyScope);
}
