using System.Text;
using System.Text.Json;
using FSTService.Api;
using FSTService.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class PublicationApiResponseCacheMiddlewareTests
{
    [Fact]
    public async Task Unclassified_route_never_reads_or_writes_cache()
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                "maintenance"));
        fixture.MetaDb.GetCurrentCacheLookup(
                Arg.Any<string>())
            .Returns(new PublicationCacheLookup(
                true,
                Cached(Encoding.UTF8.GetBytes(
                    "{\"mustNotLeak\":true}"))));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            context =>
            {
                nextCalled = true;
                context.Response.StatusCode =
                    StatusCodes.Status418ImATeapot;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = ContextWithMetadata(
            "/api/songs",
            "/api/songs");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status418ImATeapot,
            context.Response.StatusCode);
        fixture.MetaDb.DidNotReceive()
            .GetCurrentCacheLookup(
                Arg.Any<string>());
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Authorized_private_route_outside_deny_patterns_never_caches()
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                "maintenance"));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            context =>
            {
                nextCalled = true;
                context.Response.StatusCode =
                    StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = ContextWithMetadata(
            "/api/private-cache-probe",
            "/api/private-cache-probe",
            new AdminPrivate(
                "authorization test route"),
            new AuthorizeAttribute(),
            new EnableRateLimitingAttribute(
                "protected"));

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status401Unauthorized,
            context.Response.StatusCode);
        fixture.MetaDb.DidNotReceive()
            .GetCurrentCacheLookup(
                Arg.Any<string>());
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Conflicting_future_route_metadata_fails_closed()
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                "maintenance"));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = ContextWithMetadata(
            "/api/songs",
            "/api/songs",
            PublicationBound.Instance,
            new AdminPrivate(
                "conflicting drift"));

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        fixture.MetaDb.DidNotReceive()
            .GetCurrentCacheLookup(
                Arg.Any<string>());
    }

    [Fact]
    public async Task Frozen_songs_bypasses_publication_cache_and_reaches_live_endpoint()
    {
        var json = Encoding.UTF8.GetBytes("{\"songs\":[1]}");
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                PublicReadFreezeState
                    .MaxScoreMaintenanceReasonPrefix
                + new string('a', 64)));
        fixture.MetaDb.GetCurrentCacheLookup(
                Arg.Is<string>(key =>
                    key == PublicationApiCacheKeys.Songs))
            .Returns(new PublicationCacheLookup(
                true,
                Cached(json)));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            "/api/songs",
            "/api/songs");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        Assert.Empty(
            context.Response.Headers[
                "X-FST-Public-Cache"].ToString());
        fixture.MetaDb.DidNotReceive()
            .GetCurrentCacheLookup(
                Arg.Any<string>());
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Write_through_handles_build_exception_and_rejected_or_duplicate_canonical_store()
    {
        var json = Encoding.UTF8.GetBytes("{\"rankBy\":\"adjusted\",\"pageSize\":25}");
        var etag = ResponseCacheService.ComputeETag(json);

        // 1. Build exception restores body stream and propagates.
        var errorFixture = Fixture(PublicReadFreezeState.NotFrozen);
        var errorMiddleware = new PublicApiResponseCacheMiddleware(
            _ => throw new InvalidOperationException("handler boom"),
            NullLogger<PublicApiResponseCacheMiddleware>.Instance);
        var errorContext = Context("/api/rankings/overview?pageSize=25", "/api/rankings/overview");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            errorMiddleware.InvokeAsync(
                errorContext,
                errorFixture.MetaDb,
                errorFixture.Gate,
                errorFixture.Telemetry,
                cacheService: errorFixture.Cache));

        // 2. Rejected L2 store still flushes the built response.
        var rejectedFixture = Fixture(PublicReadFreezeState.NotFrozen);
        rejectedFixture.MetaDb.TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>())
            .Returns((PublicationCachedResponse?)null);
        var rejectedMiddleware = new PublicApiResponseCacheMiddleware(
            async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                ctx.Response.Headers.ETag = etag;
                await ctx.Response.Body.WriteAsync(json);
            },
            NullLogger<PublicApiResponseCacheMiddleware>.Instance);
        var rejectedContext = Context("/api/rankings/overview?pageSize=25", "/api/rankings/overview");
        await rejectedMiddleware.InvokeAsync(
            rejectedContext,
            rejectedFixture.MetaDb,
            rejectedFixture.Gate,
            rejectedFixture.Telemetry,
            cacheService: rejectedFixture.Cache);
        Assert.Equal(StatusCodes.Status200OK, rejectedContext.Response.StatusCode);

        // 3. Matching canonical row already present skips duplicate L2 write.
        var dupFixture = Fixture(PublicReadFreezeState.NotFrozen);
        var lookupCount = 0;
        dupFixture.MetaDb.GetCurrentCacheLookup("rankings:overview:adjusted:25")
            .Returns(_ =>
            {
                lookupCount++;
                return lookupCount <= 2
                    ? new PublicationCacheLookup(true, null)
                    : new PublicationCacheLookup(true, Cached(json));
            });
        var dupContext = Context("/api/rankings/overview?pageSize=25", "/api/rankings/overview");
        await rejectedMiddleware.InvokeAsync(
            dupContext,
            dupFixture.MetaDb,
            dupFixture.Gate,
            dupFixture.Telemetry,
            cacheService: dupFixture.Cache);
        Assert.Equal("build", dupContext.Response.Headers["X-FST-Public-Cache"].ToString());
        dupFixture.MetaDb.DidNotReceive().TrySetCurrentCachedResponse(
            Arg.Any<long>(),
            Arg.Any<string>(),
            Arg.Any<byte[]>(),
            Arg.Any<string>());
    }

    [Fact]
    public async Task Warm_L1_hit_reads_one_safety_snapshot_and_no_L2()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var json = Encoding.UTF8.GetBytes(
            "{\"rankBy\":\"adjusted\","
            + "\"pageSize\":25}");
        fixture.MetaDb.GetCurrentCacheLookup(
                "rankings:overview:adjusted:25")
            .Returns(new PublicationCacheLookup(
                true,
                Cached(json)));
        var primeContext = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");
        var plan = Plan(primeContext);
        Assert.Equal(
            PublicationApiCacheTier.L2,
            fixture.Cache.TryGetCurrent(plan)!
                .Value.Tier);
        fixture.MetaDb.ClearReceivedCalls();
        var nextCalled = false;
        var middleware =
            new PublicApiResponseCacheMiddleware(
                _ =>
                {
                    nextCalled = true;
                    return Task.CompletedTask;
                },
                NullLogger<
                    PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.False(nextCalled);
        Assert.Equal(
            "l1",
            context.Response.Headers[
                "X-FST-Public-Cache-Tier"]);
        fixture.MetaDb.Received(1)
            .GetPublicReadFreezeState();
        fixture.MetaDb.Received(1)
            .GetFailedCandidateReadIsolationState();
        fixture.MetaDb.DidNotReceive()
            .GetCurrentCacheLookup(
                Arg.Any<string>());
    }

    [Fact]
    public async Task Frozen_songs_miss_reaches_live_endpoint_without_write()
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                PublicReadFreezeState
                    .MaxScoreMaintenanceReasonPrefix
                + new string('b', 64)));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            "/api/songs",
            "/api/songs");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Lazy_build_preserves_bytes_and_etag_then_stores()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var json = Encoding.UTF8.GetBytes(
            "{\"rankBy\":\"adjusted\",\"pageSize\":25}");
        fixture.MetaDb.TrySetCurrentCachedResponse(
                42,
                Arg.Any<string>(),
                Arg.Is<byte[]>(bytes =>
                    bytes.SequenceEqual(json)),
                ResponseCacheService.ComputeETag(json))
            .Returns(Cached(json));
        var middleware = new PublicApiResponseCacheMiddleware(
            async context =>
            {
                context.Response.StatusCode =
                    StatusCodes.Status200OK;
                context.Response.ContentType =
                    "application/json; charset=utf-8";
                await context.Response.Body.WriteAsync(json);
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance,
            TimeSpan.FromMilliseconds(100));
        var context = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.Equal(
            Encoding.UTF8.GetString(json),
            await Body(context));
        Assert.Equal(
            ResponseCacheService.ComputeETag(json),
            context.Response.Headers.ETag);
        Assert.Equal(
            "build",
            context.Response.Headers[
                "X-FST-Public-Cache"]);
        fixture.MetaDb.Received(1)
            .TrySetCurrentCachedResponse(
                42,
                "rankings:overview:adjusted:25",
                Arg.Any<byte[]>(),
                ResponseCacheService.ComputeETag(json));
        Assert.Contains(
            fixture.Telemetry.Snapshot().Operations,
            operation =>
                operation.Operation
                == PublicationApiCacheOperation.BuildStored);
    }

    [Fact]
    public async Task Slow_lazy_build_is_served_but_not_stored()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var middleware = new PublicApiResponseCacheMiddleware(
            async context =>
            {
                await Task.Delay(20);
                context.Response.StatusCode =
                    StatusCodes.Status200OK;
                context.Response.ContentType =
                    "application/json";
                await context.Response.WriteAsync(
                    "{\"slow\":true}");
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance,
            TimeSpan.FromMilliseconds(1));
        var context = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
        Assert.Contains(
            fixture.Telemetry.Snapshot().Operations,
            operation =>
                operation.Operation
                == PublicationApiCacheOperation
                    .BuildRejectedSlow);
    }

    [Fact]
    public async Task Concurrent_lazy_misses_compute_once()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        PublicationCachedResponse? stored = null;
        fixture.MetaDb.GetCurrentCacheLookup(
                Arg.Any<string>())
            .Returns(_ => new PublicationCacheLookup(
                true,
                stored));
        fixture.MetaDb.TrySetCurrentCachedResponse(
                42,
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>())
            .Returns(call =>
            {
                var json = call.ArgAt<byte[]>(2);
                stored = Cached(json) with
                {
                    CacheKey = call.ArgAt<string>(1),
                };
                return stored;
            });
        var builds = 0;
        var middleware = new PublicApiResponseCacheMiddleware(
            async context =>
            {
                Interlocked.Increment(ref builds);
                await Task.Delay(50);
                context.Response.StatusCode =
                    StatusCodes.Status200OK;
                context.Response.ContentType =
                    "application/json";
                await context.Response.WriteAsync(
                    "{\"singleFlight\":true}");
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var first = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");
        var second = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await Task.WhenAll(
            middleware.InvokeAsync(
                first,
                fixture.MetaDb,
                fixture.Gate,
                fixture.Telemetry,
                cacheService: fixture.Cache),
            middleware.InvokeAsync(
                second,
                fixture.MetaDb,
                fixture.Gate,
                fixture.Telemetry,
                cacheService: fixture.Cache));

        Assert.Equal(1, builds);
        Assert.Equal(await Body(first), await Body(second));
        Assert.Equal(
            first.Response.Headers.ETag.ToString(),
            second.Response.Headers.ETag.ToString());
        fixture.MetaDb.Received(1)
            .TrySetCurrentCachedResponse(
                42,
                "rankings:overview:adjusted:25",
                Arg.Any<byte[]>(),
                Arg.Any<string>());
        Assert.Contains(
            new[]
            {
                first.Response.Headers[
                    "X-FST-Public-Cache"].ToString(),
                second.Response.Headers[
                    "X-FST-Public-Cache"].ToString(),
            },
            value => value == "build");
        Assert.Contains(
            new[]
            {
                first.Response.Headers[
                    "X-FST-Public-Cache"].ToString(),
                second.Response.Headers[
                    "X-FST-Public-Cache"].ToString(),
            },
            value => value == "hit");
        Assert.Contains(
            fixture.Telemetry.Snapshot().Operations,
            operation =>
                operation.Operation
                == PublicationApiCacheOperation
                    .SingleFlightWait);
    }

    [Fact]
    public async Task Lazy_overview_hit_revalidates_binding_after_build_lease()
    {
        using var database = new Helpers.InMemoryMetaDatabase();
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var json = Encoding.UTF8.GetBytes(
            "{\"mustNotLeak\":true}");
        fixture.MetaDb.GetCurrentCacheLookup(
                "rankings:overview:adjusted:25")
            .Returns(new PublicationCacheLookup(
                true,
                Cached(json)));
        fixture.MetaDb.GetPublicationSurfaceSourceEvidence(
                42,
                PublicationSurfaceNames.SoloScopeSources,
                Arg.Any<int>())
            .Returns(new PublicationSurfaceSourceEvidence(
                PublicationSurfaceNames.SoloScopeSources,
                Exists: false,
                PublicationId: 42,
                ScrapeId: 1302,
                RowCount: 0,
                ContentHash: null));
        var publicationService =
            new PublicationReadContextService(
                fixture.MetaDb,
                database.DataSource,
                Microsoft.Extensions.Options.Options.Create(
                    new FeatureOptions
                    {
                        UsePublishedScopeSources = true,
                    }));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            context =>
            {
                nextCalled = true;
                context.Response.StatusCode =
                    StatusCodes.Status503ServiceUnavailable;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            publicationService,
            fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status503ServiceUnavailable,
            context.Response.StatusCode);
        Assert.False(
            context.Response.Headers.ContainsKey(
                "X-FST-Public-Cache"));
        Assert.DoesNotContain(
            "mustNotLeak",
            await Body(context),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_invalid_overview_hits_retry_downstream_without_serving_cache()
    {
        using var database = new Helpers.InMemoryMetaDatabase();
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var json = Encoding.UTF8.GetBytes(
            "{\"mustNotLeak\":true}");
        fixture.MetaDb.GetCurrentCacheLookup(
                "rankings:overview:adjusted:25")
            .Returns(new PublicationCacheLookup(
                true,
                Cached(json)));
        fixture.MetaDb.GetPublicationSurfaceSourceEvidence(
                42,
                PublicationSurfaceNames.SoloScopeSources,
                Arg.Any<int>())
            .Returns(new PublicationSurfaceSourceEvidence(
                PublicationSurfaceNames.SoloScopeSources,
                Exists: false,
                PublicationId: 42,
                ScrapeId: 1302,
                RowCount: 0,
                ContentHash: null));
        var publicationService =
            new PublicationReadContextService(
                fixture.MetaDb,
                database.DataSource,
                Microsoft.Extensions.Options.Options.Create(
                    new FeatureOptions
                    {
                        UsePublishedScopeSources = true,
                    }));
        var downstreamCalls = 0;
        var middleware = new PublicApiResponseCacheMiddleware(
            async context =>
            {
                Interlocked.Increment(
                    ref downstreamCalls);
                await Task.Delay(50);
                context.Response.StatusCode =
                    StatusCodes.Status503ServiceUnavailable;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var first = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");
        var second = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await Task.WhenAll(
            middleware.InvokeAsync(
                first,
                fixture.MetaDb,
                fixture.Gate,
                fixture.Telemetry,
                publicationService,
                fixture.Cache),
            middleware.InvokeAsync(
                second,
                fixture.MetaDb,
                fixture.Gate,
                fixture.Telemetry,
                publicationService,
                fixture.Cache));

        Assert.Equal(2, downstreamCalls);
        Assert.All(
            new[] { first, second },
            context =>
            {
                Assert.Equal(
                    StatusCodes.Status503ServiceUnavailable,
                    context.Response.StatusCode);
                Assert.False(
                    context.Response.Headers.ContainsKey(
                        "X-FST-Public-Cache"));
            });
        Assert.DoesNotContain(
            "mustNotLeak",
            await Body(first),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "mustNotLeak",
            await Body(second),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_build_does_not_poison_cache()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var middleware = new PublicApiResponseCacheMiddleware(
            _ => throw new InvalidOperationException(
                "injected"),
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => middleware.InvokeAsync(
                context,
                fixture.MetaDb,
                fixture.Gate,
                fixture.Telemetry,
                cacheService: fixture.Cache));

        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
        Assert.Null(fixture.Cache.TryGetCurrent(
            Plan(context)));
        Assert.Contains(
            fixture.Telemetry.Snapshot().Operations,
            operation =>
                operation.Operation
                == PublicationApiCacheOperation.BuildError
                && operation.ErrorType
                == nameof(InvalidOperationException));
    }

    [Fact]
    public async Task Cancelled_build_releases_single_flight_and_retry_stores()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        PublicationCachedResponse? stored = null;
        fixture.MetaDb.GetCurrentCacheLookup(
                Arg.Any<string>())
            .Returns(_ => new PublicationCacheLookup(
                true,
                stored));
        fixture.MetaDb.TrySetCurrentCachedResponse(
                42,
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>())
            .Returns(call =>
            {
                stored = Cached(
                    call.ArgAt<byte[]>(2)) with
                {
                    CacheKey =
                        call.ArgAt<string>(1),
                };
                return stored;
            });
        var buildAttempt = 0;
        var started =
            new TaskCompletionSource(
                TaskCreationOptions
                    .RunContinuationsAsynchronously);
        var middleware = new PublicApiResponseCacheMiddleware(
            async context =>
            {
                if (Interlocked.Increment(
                        ref buildAttempt) == 1)
                {
                    started.TrySetResult();
                    await Task.Delay(
                        Timeout.InfiniteTimeSpan,
                        context.RequestAborted);
                    return;
                }

                context.Response.StatusCode =
                    StatusCodes.Status200OK;
                context.Response.ContentType =
                    "application/json";
                await context.Response.WriteAsync(
                    "{\"retry\":true}");
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        using var cancellation =
            new CancellationTokenSource();
        var cancelled = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");
        cancelled.RequestAborted =
            cancellation.Token;
        var cancelledTask = middleware.InvokeAsync(
            cancelled,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);
        await started.Task.WaitAsync(
            TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<
            OperationCanceledException>(
            () => cancelledTask);
        Assert.Null(stored);
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());

        var retry = Context(
            "/api/rankings/overview?pageSize=25",
            "/api/rankings/overview");
        await middleware.InvokeAsync(
            retry,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.Equal(
            "{\"retry\":true}",
            await Body(retry));
        Assert.NotNull(stored);
        fixture.MetaDb.Received(1)
            .TrySetCurrentCachedResponse(
                42,
                "rankings:overview:adjusted:25",
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public void Telemetry_hashes_account_bearing_cache_keys()
    {
        var telemetry = new PublicApiCacheTelemetry();
        var context = Context(
            "/api/player/account-secret",
            "/api/player/{accountId}");

        telemetry.RecordOperation(
            context,
            "public-route:/api/player/account-secret",
            42,
            "revision",
            PublicationApiCacheOperation.L2Hit,
            TimeSpan.FromMilliseconds(2),
            128);

        var trace = Assert.Single(
            telemetry.Snapshot().Operations);
        Assert.DoesNotContain(
            "account-secret",
            trace.CacheKeyHash,
            StringComparison.Ordinal);
        Assert.Equal(16, trace.CacheKeyHash.Length);
        Assert.Equal(
            "/api/player/{accountId}",
            trace.RoutePattern);
    }

    [Fact]
    public void Telemetry_snapshot_redacts_profile_team_key_and_error_message()
    {
        const string accountId =
            "account-secret-123";
        const string teamKey =
            "team-secret-456";
        const string profileId =
            "profile-secret-789";
        var telemetry =
            new PublicApiCacheTelemetry();
        var context = Context(
            $"/api/player/{accountId}",
            "/api/player/{accountId}");
        context.Request.Headers[
            SelectedProfileHeaders
                .SelectedProfileIdHeader] =
            profileId;
        context.Request.Headers[
            SelectedProfileHeaders
                .SelectedBandTeamKeyHeader] =
            teamKey;
        var rawCacheKey =
            $"public-route:/api/player/{accountId}"
            + $"|profileId={profileId}"
            + $"|teamKey={teamKey}";

        telemetry.RecordOperation(
            context,
            rawCacheKey,
            42,
            new string('a', 64),
            PublicationApiCacheOperation
                .BuildError,
            TimeSpan.FromMilliseconds(3),
            512,
            new InvalidOperationException(
                $"must not expose {accountId} {teamKey} {profileId}"));

        var serialized = JsonSerializer.Serialize(
            telemetry.Snapshot());
        Assert.DoesNotContain(
            accountId,
            serialized,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            teamKey,
            serialized,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            profileId,
            serialized,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            rawCacheKey,
            serialized,
            StringComparison.Ordinal);
        var trace = Assert.Single(
            telemetry.Snapshot().Operations);
        Assert.Equal(16, trace.CacheKeyHash.Length);
        Assert.Matches(
            "^[0-9a-f]{16}$",
            trace.CacheKeyHash);
        Assert.NotNull(trace.Revision);
        Assert.Matches(
            "^[0-9a-f]{16}$",
            trace.Revision);
        Assert.NotEqual(
            new string('a', 16),
            trace.Revision);
        Assert.Equal(
            nameof(InvalidOperationException),
            trace.ErrorType);
        Assert.Equal(
            "/api/player/{accountId}",
            trace.RoutePattern);
    }

    private const string BandSongsTarget =
        "/api/rankings/bands/Band_Duets/acct-a:acct-b/songs?limit=5";

    private const string BandSongsPattern =
        "/api/rankings/bands/{bandType}/{teamKey}/songs";

    private static readonly byte[] PublishedBandSongsJson =
        Encoding.UTF8.GetBytes(
            "{\"bandType\":\"Band_Duets\","
            + "\"teamKey\":\"acct-a:acct-b\","
            + "\"best\":[{\"songId\":\"song-1\"}],"
            + "\"worst\":[{\"songId\":\"song-2\"}]}");

    [Theory]
    [InlineData("scrape")]
    [InlineData("post-process")]
    [InlineData("publish")]
    public async Task Frozen_band_songs_without_selected_headers_serve_last_published_response(
        string reason)
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                reason));
        var headerlessKey = Plan(
                Context(
                    BandSongsTarget,
                    BandSongsPattern))
            .RequestCacheKey;
        fixture.MetaDb.GetCurrentCacheLookup(
                headerlessKey)
            .Returns(new PublicationCacheLookup(
                true,
                Cached(PublishedBandSongsJson)));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            context =>
            {
                nextCalled = true;
                context.Response.StatusCode =
                    StatusCodes.Status503ServiceUnavailable;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            BandSongsTarget,
            BandSongsPattern);

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.False(nextCalled);
        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        Assert.Equal(
            "hit",
            context.Response.Headers[
                "X-FST-Public-Cache"]);
        Assert.Equal(
            Encoding.UTF8.GetString(PublishedBandSongsJson),
            await Body(context));
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Unpromoted_band_projection_without_selected_headers_serves_last_published_response()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var headerlessKey = Plan(
                Context(
                    BandSongsTarget,
                    BandSongsPattern))
            .RequestCacheKey;
        fixture.MetaDb.GetCurrentCacheLookup(
                headerlessKey)
            .Returns(new PublicationCacheLookup(
                true,
                Cached(PublishedBandSongsJson)));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            context =>
            {
                nextCalled = true;
                context.Response.StatusCode =
                    StatusCodes.Status503ServiceUnavailable;
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            BandSongsTarget,
            BandSongsPattern);

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.False(nextCalled);
        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        Assert.Equal(
            Encoding.UTF8.GetString(PublishedBandSongsJson),
            await Body(context));
    }

    [Fact]
    public async Task Web_band_songs_read_with_selected_headers_stores_under_shared_key()
    {
        var fixture = Fixture(
            PublicReadFreezeState.NotFrozen);
        var headerlessKey = Plan(
                Context(
                    BandSongsTarget,
                    BandSongsPattern))
            .RequestCacheKey;
        fixture.MetaDb.TrySetCurrentCachedResponse(
                42,
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>())
            .Returns(Cached(PublishedBandSongsJson));
        var middleware = new PublicApiResponseCacheMiddleware(
            async context =>
            {
                context.Response.StatusCode =
                    StatusCodes.Status200OK;
                context.Response.ContentType =
                    "application/json; charset=utf-8";
                await context.Response.Body.WriteAsync(
                    PublishedBandSongsJson);
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance,
            TimeSpan.FromSeconds(5));
        var context = Context(
            BandSongsTarget,
            BandSongsPattern);
        context.Request.Headers[
            SelectedProfileHeaders
                .SelectedProfileTypeHeader] = "player";
        context.Request.Headers[
            SelectedProfileHeaders
                .SelectedProfileIdHeader] = "acct-a";

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.Equal(
            "build",
            context.Response.Headers[
                "X-FST-Public-Cache"]);
        Assert.Equal(
            Encoding.UTF8.GetString(PublishedBandSongsJson),
            await Body(context));
        fixture.MetaDb.Received(1)
            .TrySetCurrentCachedResponse(
                42,
                headerlessKey,
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Frozen_band_songs_miss_keeps_distinct_unavailable_response()
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                "scrape"));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            context =>
            {
                nextCalled = true;
                context.Response.StatusCode =
                    StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.CacheControl =
                    "no-store";
                return Task.CompletedTask;
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            BandSongsTarget,
            BandSongsPattern);

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status503ServiceUnavailable,
            context.Response.StatusCode);
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Frozen_single_flight_miss_continues_nonempty_response_when_cached_reads_are_not_required()
    {
        var metaDb = Substitute.For<IMetaDatabase>();
        metaDb.GetPublicReadFreezeState().Returns(
            PublicReadFreezeState.NotFrozen,
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                "scrape"),
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                "scrape"));
        var gate = new PublicReadGateService(
            metaDb,
            NullLogger<PublicReadGateService>.Instance);
        var cache =
            new PublicationApiResponseCacheService(
                metaDb,
                gate,
                () => 42,
                NullLogger<
                    PublicationApiResponseCacheService>.Instance);
        var expected = Encoding.UTF8.GetBytes(
            "{\"computed\":true}");
        var middleware =
            new PublicApiResponseCacheMiddleware(
                async context =>
                {
                    context.Response.StatusCode =
                        StatusCodes.Status200OK;
                    context.Response.ContentType =
                        "application/json";
                    await context.Response.Body.WriteAsync(
                        expected);
                },
                NullLogger<
                    PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            BandSongsTarget,
            BandSongsPattern);

        await middleware.InvokeAsync(
            context,
            metaDb,
            gate,
            new PublicApiCacheTelemetry(),
            cacheService: cache);

        Assert.Equal(
            "{\"computed\":true}",
            await Body(context));
        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
    }

    [Fact]
    public async Task Frozen_single_flight_miss_blocks_when_cached_reads_are_required()
    {
        var metaDb = Substitute.For<IMetaDatabase>();
        var frozen = new PublicReadFreezeState(
            true,
            DateTime.UtcNow,
            1302,
            PublicReadFreezeState.PublicationCommitDeferredReason);
        metaDb.GetPublicReadFreezeState().Returns(
            PublicReadFreezeState.NotFrozen,
            frozen);
        var gate = new PublicReadGateService(
            metaDb,
            NullLogger<PublicReadGateService>.Instance);
        var cache = new PublicationApiResponseCacheService(
            metaDb,
            gate,
            () => 42,
            NullLogger<PublicationApiResponseCacheService>.Instance);
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(BandSongsTarget, BandSongsPattern);

        await middleware.InvokeAsync(
            context,
            metaDb,
            gate,
            new PublicApiCacheTelemetry(),
            cacheService: cache);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("no-store")]
    [InlineData("private")]
    [InlineData("PrIvAtE=\"Set-Cookie\"")]
    public async Task Cache_forbidden_response_is_not_written_to_either_cache(
        string cacheControl)
    {
        var fixture =
            Fixture(PublicReadFreezeState.NotFrozen);
        fixture.MetaDb.TrySetCurrentCachedResponse(
                42,
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>())
            .Returns(Cached(PublishedBandSongsJson));
        var calls = 0;
        var middleware =
            new PublicApiResponseCacheMiddleware(
                async context =>
                {
                    calls++;
                    context.Response.StatusCode =
                        StatusCodes.Status200OK;
                    context.Response.ContentType =
                        "application/json";
                    context.Response.Headers.CacheControl =
                        cacheControl;
                    await context.Response.Body.WriteAsync(
                        PublishedBandSongsJson);
                },
                NullLogger<
                    PublicApiResponseCacheMiddleware>.Instance);
        var context = Context(
            BandSongsTarget,
            BandSongsPattern);

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        var secondContext = Context(
            BandSongsTarget,
            BandSongsPattern);
        await middleware.InvokeAsync(
            secondContext,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.Equal(2, calls);
        Assert.Equal(
            Encoding.UTF8.GetString(PublishedBandSongsJson),
            await Body(context));
        Assert.Equal(
            Encoding.UTF8.GetString(PublishedBandSongsJson),
            await Body(secondContext));
        fixture.MetaDb.DidNotReceive()
            .TrySetCurrentCachedResponse(
                Arg.Any<long>(),
                Arg.Any<string>(),
                Arg.Any<byte[]>(),
                Arg.Any<string>());
    }

    [Fact]
    public async Task Frozen_rivals_miss_continues_to_endpoint_when_cached_reads_are_required()
    {
        var fixture = Fixture(
            new PublicReadFreezeState(
                true,
                DateTime.UtcNow,
                1302,
                PublicReadFreezeState.PublicationCommitDeferredReason));
        var nextCalled = false;
        var middleware = new PublicApiResponseCacheMiddleware(
            async ctx =>
            {
                nextCalled = true;
                ctx.Response.StatusCode =
                    StatusCodes.Status200OK;
                await ctx.Response.WriteAsync(
                    "{\"source\":\"precomputed\"}");
            },
            NullLogger<
                PublicApiResponseCacheMiddleware>.Instance);
        var context = ContextWithMetadata(
            "/api/player/acct_1/rivals/03/pub_rival?limit=0",
            "/api/player/{accountId}/rivals/{combo}/{rivalId}",
            PublicationBound.Instance,
            EndpointHandlesFailedCandidateRead.Instance);
        var plan = Plan(context);

        Assert.True(plan.FreezeCritical);
        Assert.True(plan.AllowWriteThrough);
        Assert.True(plan.EndpointHandlesFrozenMiss);

        await middleware.InvokeAsync(
            context,
            fixture.MetaDb,
            fixture.Gate,
            fixture.Telemetry,
            cacheService: fixture.Cache);

        Assert.True(nextCalled);
        Assert.Equal(
            StatusCodes.Status200OK,
            context.Response.StatusCode);
        Assert.Equal(
            "miss",
            context.Response.Headers["X-FST-Public-Cache"]);
    }

    private static CacheFixture Fixture(
        PublicReadFreezeState state)
    {
        var metaDb = Substitute.For<IMetaDatabase>();
        metaDb.GetPublicReadFreezeState().Returns(state);
        var gate = new PublicReadGateService(
            metaDb,
            NullLogger<PublicReadGateService>.Instance);
        var cache = new PublicationApiResponseCacheService(
            metaDb,
            gate,
            () => 42,
            NullLogger<
                PublicationApiResponseCacheService>.Instance);
        return new CacheFixture(
            metaDb,
            gate,
            cache,
            new PublicApiCacheTelemetry());
    }

    private static PublicationCachedResponse Cached(
        byte[] json) => new(
        42,
        1302,
        DateTime.UtcNow,
        json,
        ResponseCacheService.ComputeETag(json),
        DateTime.UtcNow,
        "application/json",
        Convert.ToHexString(
            System.Security.Cryptography.SHA256
                .HashData(json))
            .ToLowerInvariant());

    private static DefaultHttpContext Context(
        string target,
        string pattern) =>
        ContextWithMetadata(
            target,
            pattern,
            PublicationBound.Instance);

    private static DefaultHttpContext ContextWithMetadata(
        string target,
        string pattern,
        params object[] endpointMetadata)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        var separator = target.IndexOf('?');
        context.Request.Path = separator < 0
            ? target
            : target[..separator];
        if (separator >= 0)
        {
            context.Request.QueryString =
                new QueryString(target[separator..]);
        }
        var metadata = new List<object>
        {
            new HttpMethodMetadata(
                [HttpMethods.Get]),
        };
        metadata.AddRange(endpointMetadata);
        context.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse(pattern),
            0,
            new EndpointMetadataCollection(
                metadata),
            pattern));
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> Body(
        HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(
            context.Response.Body,
            Encoding.UTF8,
            leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static PublicApiCacheRequestPlan Plan(
        HttpContext context)
    {
        Assert.True(
            PublicApiResponseCachePolicy
                .TryCreateRequestPlan(
                    context,
                    out var plan));
        return plan;
    }

    private sealed record CacheFixture(
        IMetaDatabase MetaDb,
        PublicReadGateService Gate,
        PublicationApiResponseCacheService Cache,
        PublicApiCacheTelemetry Telemetry);
}
