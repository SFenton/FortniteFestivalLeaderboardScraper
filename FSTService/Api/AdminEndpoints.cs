using FortniteFestival.Core.Services;
using FSTService.Auth;
using FSTService.Persistence;
using FSTService.Persistence.Maintenance;
using FSTService.Scraping;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Api;

public static partial class ApiEndpoints
{
    public static void MapAdminEndpoints(this WebApplication app)
    {
        app.MapGet("/api/status", (
            GlobalLeaderboardPersistence persistence,
            IMetaDatabase metaDb) =>
        {
            var lastRun = metaDb.GetLastCompletedScrapeRun();
            var counts = persistence.GetEntryCounts();
            var totalEntries = counts.Values.Sum();

            return Results.Ok(new
            {
                lastScrape = lastRun is null ? null : new
                {
                    id            = lastRun.Id,
                    startedAt     = lastRun.StartedAt,
                    completedAt   = lastRun.CompletedAt,
                    songsScraped  = lastRun.SongsScraped,
                    totalEntries  = lastRun.TotalEntries,
                    totalRequests = lastRun.TotalRequests,
                    totalBytes    = lastRun.TotalBytes,
                },
                instruments = counts,
                totalEntries
            });
        })
        .WithTags("Status")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapGet("/api/admin/epic-token", async (TokenManager tokenManager, CancellationToken ct) =>
        {
            var accessToken = await tokenManager.GetAccessTokenAsync(ct);
            if (accessToken is null)
                return Results.Problem("No access token available. Service may need re-authentication.");

            return Results.Ok(new
            {
                accessToken,
                accountId = tokenManager.AccountId,
                displayName = tokenManager.DisplayName,
                expiresAt = tokenManager.ExpiresAt,
            });
        })
        .WithTags("Admin")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapPost("/api/admin/shop/refresh", async (
            ItemShopService shopService,
            IOptions<ScraperOptions> scraperOptions,
            ILogger<ItemShopService> log,
            CancellationToken ct) =>
        {
            if (!scraperOptions.Value.EnableItemShopRefresh)
            {
                return Results.Conflict(new
                {
                    success = false,
                    error = "item_shop_refresh_disabled",
                    message =
                        "Item Shop provider refresh is disabled for this service role.",
                });
            }

            try
            {
                var result = await shopService.TriggerScrapeAsync(ct);
                return Results.Ok(new
                {
                    success = result >= 0,
                    matchedCount = result >= 0 ? result : shopService.InShopSongIds.Count,
                    contentChanged = result >= 0,
                    scrapedAt = shopService.LastScrapedAt,
                });
            }
            catch (HttpRequestException ex)
            {
                log.LogError(ex, "Shop scrape failed: {Message}", ex.Message);
                return Results.Json(new
                {
                    success = false,
                    error = ex.Message,
                    scrapedAt = shopService.LastScrapedAt,
                }, statusCode: 502);
            }
        })
        .WithTags("Admin")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        // ─── FirstSeenSeason endpoints ────────────────────

        app.MapGet("/api/firstseen", (
            HttpContext httpContext,
            IMetaDatabase metaDb,
            ScrapeTimePrecomputer precomputer,
            [FromKeyedServices("LeaderboardAllCache")]
            ResponseCacheService publicationCache) =>
        {
            // ── Check precomputed store ──
            {
                var result = CacheHelper.ServeIfCached(httpContext, precomputer.TryGet("firstseen"));
                if (result is not null) return result;
            }

            var frozenMiss = CacheHelper.ServeUnavailableIfFrozen(
                httpContext,
                publicationCache);
            if (frozenMiss is not null) return frozenMiss;

            var all = metaDb.GetAllFirstSeenSeasons();
            var songs = all.Select(kvp => new
            {
                songId = kvp.Key,
                firstSeenSeason = kvp.Value.FirstSeenSeason,
                estimatedSeason = kvp.Value.EstimatedSeason,
                calculationVersion = kvp.Value.CalculationVersion,
            }).ToList();
            return Results.Ok(new { count = songs.Count, songs });
        })
        .WithTags("FirstSeenSeason")
        .RequireRateLimiting("public");

        app.MapPost("/api/firstseen/calculate", async (
            FirstSeenSeasonCalculator calculator,
            FestivalService festivalService,
            TokenManager tokenManager,
            HistoryReconstructor historyReconstructor,
            SharedDopPool pool,
            CancellationToken ct) =>
        {
            var accessToken = await tokenManager.GetAccessTokenAsync(ct);
            if (accessToken is null)
                return Results.Problem("No access token available. Service may need re-authentication.");

            var callerAccountId = tokenManager.AccountId!;

            if (festivalService.Songs.Count == 0)
            {
                await festivalService.InitializeAsync();
                if (festivalService.Songs.Count == 0)
                    return Results.Problem("Song catalog is empty.");
            }

            var seasonWindows = await historyReconstructor.DiscoverSeasonWindowsAsync(
                accessToken,
                callerAccountId,
                ct);
            var calculated = await calculator.CalculateAsync(
                festivalService,
                accessToken,
                callerAccountId,
                pool,
                ct,
                seasonWindows,
                authoritativeDiscoveryFresh: seasonWindows.Any(
                    static window =>
                        window.IsFreshAuthoritative
                        && window.SourceKind == "event_api"));

            return Results.Ok(new
            {
                songsCalculated = calculated,
                message = calculated > 0
                    ? $"Calculated FirstSeenSeason for {calculated} song(s)."
                    : "All songs already have FirstSeenSeason set."
            });
        })
        .WithTags("FirstSeenSeason")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        // ── Path regeneration (admin) ───────────────────────────
        app.MapPost("/api/admin/regenerate-paths", async (
            string? songId,
            bool? force,
            PathGenerationCoordinator pathGeneration,
            FestivalService festivalService,
            IHostApplicationLifetime lifetime,
            IOptions<ScraperOptions> scraperOptions,
            IMetaDatabase metaDb,
            ILogger<PathGenerationCoordinator> logger) =>
        {
            if (!scraperOptions.Value.EnablePathGeneration)
                return Results.BadRequest(new { error = "Path generation is disabled." });

            // Immediate generation promotes live song rows. While publication
            // path artifacts are the read source, that must never race a
            // candidate snapshot promotion staged for a working publication.
            var regenerationConflict =
                AdminPathRegenerationGate.GetConflictReason(
                    scraperOptions.Value,
                    metaDb.GetPublicationPointerState,
                    metaDb.HasPendingStagedPathPromotions);
            if (regenerationConflict is not null)
                return Results.Conflict(new { error = regenerationConflict });

            if (string.IsNullOrWhiteSpace(songId))
            {
                return Results.BadRequest(new
                {
                    error = "songId is required. Full-catalog legacy migration is not available through this endpoint."
                });
            }

            if (festivalService.Songs.Count == 0)
            {
                await festivalService.InitializeAsync();
                if (festivalService.Songs.Count == 0)
                    return Results.Problem("Song catalog is empty.");
            }

            var allSongs = festivalService.Songs
                .Where(s => s.track?.su is not null && !string.IsNullOrEmpty(s.track.mu))
                .Where(s => s.track.su == songId)
                .ToList();
            if (allSongs.Count == 0)
                return Results.NotFound(new { error = "No matching songs found." });

            // Fire-and-forget — use app shutdown token, not the request token
            // which gets cancelled as soon as the 202 response is sent.
            var appStopping = lifetime.ApplicationStopping;
            _ = Task.Run(async () =>
            {
                try
                {
                    await pathGeneration.GeneratePathsAsync(
                        allSongs,
                        force ?? false,
                        appStopping);
                }
                catch (OperationCanceledException) when (appStopping.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Admin path regeneration failed.");
                }
            }, appStopping);

            return Results.Accepted(value: new
            {
                message = $"Path regeneration started for song {songId}.",
                force = force ?? false,
            });
        })
        .WithTags("Paths")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        // ── Path staging deferral reset (admin) ─────────────────
        app.MapPost("/api/admin/path-generation/rearm", (
            string? songId,
            IPathDataStore pathDataStore,
            IServiceProvider services) =>
        {
            if (string.IsNullOrWhiteSpace(songId))
                return Results.BadRequest(new { error = "songId is required." });

            if (!pathDataStore.RearmPathGeneration(songId))
                return Results.NotFound(new { error = "No matching song found." });

            services
                .GetService<IAutomaticPathGenerationTrigger>()
                ?.TriggerSweep();
            var state = pathDataStore.GetPathGenerationDeferralState(songId);
            return Results.Ok(new
            {
                songId,
                message =
                    $"Automatic path staging re-armed for song {songId}.",
                pending = state?.Pending ?? false,
                reviewRequired = state?.ReviewRequired ?? false,
                nextAttemptAtUtc = state?.NextAttemptAtUtc,
                attemptCount = state?.AttemptCount ?? 0,
            });
        })
        .WithTags("Paths")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapGet("/api/backfill/{accountId}/status", (
            string accountId,
            IMetaDatabase metaDb) =>
        {
            var status = metaDb.GetBackfillStatus(accountId);
            if (status is null)
                return Results.NotFound(new { error = "No backfill found for this account." });

            return Results.Ok(new
            {
                accountId  = status.AccountId,
                status     = status.Status,
                songsChecked     = status.SongsChecked,
                totalSongsToCheck = status.TotalSongsToCheck,
                entriesFound     = status.EntriesFound,
                startedAt        = status.StartedAt,
                completedAt      = status.CompletedAt,
                errorMessage     = status.ErrorMessage,
            });
        })
        .WithTags("Backfill")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapPost("/api/backfill/{accountId}", async (
            string accountId,
            ScoreBackfiller backfiller,
            HistoryReconstructor historyReconstructor,
            FestivalService festivalService,
            TokenManager tokenManager,
            IMetaDatabase metaDb,
            RegistrationMutationCoordinator registrationMutations,
            SharedDopPool pool,
            HttpContext httpContext,
            CancellationToken ct) =>
        {
            // Verify the account is registered
            var registeredIds = metaDb.GetRegisteredAccountIds();
            if (!registeredIds.Contains(accountId))
            {
                return Results.NotFound(new { error = "Account is not registered." });
            }

            // Need a valid access token to call Epic's API
            var accessToken = await tokenManager.GetAccessTokenAsync(ct);
            if (accessToken is null)
                return Results.Problem("No access token available. Service may need re-authentication.");

            var callerAccountId = tokenManager.AccountId!;

            // Ensure song catalog is loaded
            if (festivalService.Songs.Count == 0)
            {
                await festivalService.InitializeAsync();
                if (festivalService.Songs.Count == 0)
                    return Results.Problem("Song catalog is empty. Cannot run backfill.");
            }

            try
            {
                await using var registrationLease =
                    await registrationMutations
                        .TryAcquireLeaseAsync(ct);
                await registrationLease.VerifyHeldAsync(ct);

                // ── Step 1: Backfill missing scores ──
                var found = await backfiller.BackfillAccountAsync(
                    accountId, festivalService, accessToken, callerAccountId, pool, ct: ct);

                var status = metaDb.GetBackfillStatus(accountId);

                // ── Step 2: Reconstruct score history (if not already done) ──
                int historyEntries = 0;
                var reconStatus = metaDb.GetHistoryReconStatus(accountId);
                if (reconStatus?.Status != "complete")
                {
                    await registrationLease.VerifyHeldAsync(ct);
                    var seasonWindows = await historyReconstructor.DiscoverSeasonWindowsAsync(
                        accessToken, callerAccountId, ct);

                    if (seasonWindows.Count > 0)
                    {
                        historyEntries = await historyReconstructor.ReconstructAccountAsync(
                            accountId, seasonWindows, accessToken, callerAccountId, pool, ct: ct);
                    }
                }

                return Results.Ok(new
                {
                    accountId,
                    newEntriesFound = found,
                    status = status?.Status,
                    songsChecked = status?.SongsChecked,
                    totalSongsToCheck = status?.TotalSongsToCheck,
                    entriesFound = status?.EntriesFound,
                    historyEntriesCreated = historyEntries,
                });
            }
            catch (RegistrationMutationBlockedException ex)
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                httpContext.Response.Headers["Retry-After"] = "30";
                return Results.Problem(
                    title: "Registration temporarily unavailable",
                    detail: ex.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (Npgsql.PostgresException ex)
                when (RegistrationMutationGate
                    .IsDatabaseFenceRejection(ex))
            {
                httpContext.Response.Headers.CacheControl = "no-store";
                httpContext.Response.Headers["Retry-After"] = "30";
                return Results.Problem(
                    title: "Registration temporarily unavailable",
                    detail: new RegistrationMutationBlockedException()
                        .Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
        .WithTags("Backfill")
        .RequireAuthorization()
        .RequireRateLimiting("protected");



        app.MapGet("/api/leaderboard-population", (IMetaDatabase metaDb) =>
        {
            var data = metaDb.GetAllLeaderboardPopulation();
            var result = data.Select(kv => new
            {
                songId = kv.Key.SongId,
                instrument = kv.Key.Instrument,
                totalEntries = kv.Value,
            });
            return Results.Ok(result);
        })
        .WithTags("Leaderboard")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        // ─── Database observability (pg_stat_statements, pg_stat_user_tables) ───

        app.MapGet("/api/admin/dbstats/queries", async (
            DbStatsService stats,
            string? orderBy,
            int? limit,
            ILogger<DbStatsService> log,
            CancellationToken ct) =>
        {
            try
            {
                var results = await stats.GetTopQueriesAsync(
                    orderBy: orderBy ?? "total",
                    limit: Math.Clamp(limit ?? 20, 1, 100),
                    ct);
                return Results.Ok(new { orderBy = orderBy ?? "total", count = results.Count, queries = results });
            }
            catch (PostgresException ex) when (ex.SqlState == "42P01")
            {
                // pg_stat_statements view not available
                log.LogWarning(ex, "pg_stat_statements not installed");
                return Results.Problem(
                    detail: "pg_stat_statements extension is not installed. Enable it in postgres configuration.",
                    statusCode: 503);
            }
        })
        .WithTags("Admin")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapGet("/api/admin/dbstats/bloat", async (
            DbStatsService stats,
            int? limit,
            CancellationToken ct) =>
        {
            var results = await stats.GetTableBloatAsync(
                limit: Math.Clamp(limit ?? 30, 1, 200),
                ct);
            return Results.Ok(new { count = results.Count, tables = results });
        })
        .WithTags("Admin")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapGet("/api/admin/dbstats/pressure", async (
            IDatabasePressureMonitor monitor,
            IOptions<DatabaseMaintenanceOptions> options,
            CancellationToken ct) =>
        {
            var snapshot = await monitor.GetPressureSnapshotAsync(options.Value, ct);
            return Results.Ok(snapshot);
        })
        .WithTags("Admin")
        .RequireAuthorization()
        .RequireRateLimiting("protected");

        app.MapGet("/api/admin/public-cache-telemetry", (
            PublicApiCacheTelemetry telemetry) =>
            Results.Ok(telemetry.Snapshot()))
        .WithTags("Admin")
        .RequireAuthorization()
        .RequireRateLimiting("protected");
    }
}
