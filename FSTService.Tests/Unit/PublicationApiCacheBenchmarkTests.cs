using System.Diagnostics;
using System.Text;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class PublicationApiCacheBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public PublicationApiCacheBenchmarkTests(
        ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Representative_publication_payload_meets_cold_and_warm_targets()
    {
        using var fixture = new InMemoryMetaDatabase();
        var metaDb = fixture.Db;
        var scrapeId = metaDb.StartScrapeRun();
        metaDb.BulkSetCachedResponses(
        [
            (
                Key: "seed",
                Json: new byte[] { 1 },
                ETag: "\"seed\""),
        ]);
        metaDb.CompleteScrapeRun(
            scrapeId,
            1,
            1,
            1,
            1);
        metaDb.PublishScrapeRun(
            scrapeId,
            promoteCachedResponses: false);
        var publicationId =
            metaDb.GetPublicationPointerState()
                .CurrentPublicationId!.Value;
        var json = Encoding.UTF8.GetBytes(
            "{\"payload\":\""
            + new string('x', 722_980)
            + "\"}");
        Assert.NotNull(metaDb.TrySetCurrentCachedResponse(
            publicationId,
            "rankings:overview:adjusted:10",
            json,
            ResponseCacheService.ComputeETag(json)));
        var gate = new PublicReadGateService(
            metaDb,
            NullLogger<PublicReadGateService>.Instance);
        var service = new PublicationApiResponseCacheService(
            metaDb,
            gate,
            () => publicationId,
            NullLogger<
                PublicationApiResponseCacheService>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/rankings/overview";
        context.SetEndpoint(new RouteEndpoint(
            _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/api/rankings/overview"),
            order: 0,
            new EndpointMetadataCollection(
                new HttpMethodMetadata(
                    [HttpMethods.Get]),
                PublicationBound.Instance),
            displayName: "/api/rankings/overview"));
        Assert.True(
            PublicApiResponseCachePolicy
                .TryCreateRequestPlan(
                    context,
                    out var plan));

        var cold = new List<double>();
        for (var index = 0; index < 30; index++)
        {
            service.InvalidateAll();
            var stopwatch = Stopwatch.StartNew();
            var hit = service.TryGetCurrent(plan);
            stopwatch.Stop();
            Assert.NotNull(hit);
            Assert.Equal(json.Length, hit.Value.Json.Length);
            cold.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        var warm = new List<double>();
        for (var index = 0; index < 1_000; index++)
        {
            var stopwatch = Stopwatch.StartNew();
            var hit = service.TryGetCurrent(plan);
            stopwatch.Stop();
            Assert.NotNull(hit);
            warm.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        cold.Sort();
        warm.Sort();
        var coldP50 = Percentile(
            cold,
            0.50);
        var coldP95 = Percentile95(cold);
        var warmP50 = Percentile(
            warm,
            0.50);
        var warmP95 = Percentile95(warm);
        _output.WriteLine(
            "dataset=postgres17-current-publication-cache payloadBytes={0} coldSamples={1} warmSamples={2} coldP50Ms={3:F3} coldP95Ms={4:F3} warmP50Ms={5:F3} warmP95Ms={6:F3}",
            json.Length,
            cold.Count,
            warm.Count,
            coldP50,
            coldP95,
            warmP50,
            warmP95);
        Assert.True(
            coldP95 < 500,
            $"Cold L2 p95 {coldP95:F3}ms exceeded 500ms.");
        Assert.True(
            warmP95 < 10,
            $"Warm L1 p95 {warmP95:F3}ms exceeded 10ms.");
    }

    [Fact]
    public void Lazy_write_through_meets_hard_target_at_current_row_scale()
    {
        using var fixture = new InMemoryMetaDatabase();
        var metaDb = fixture.Db;
        var scrapeId = metaDb.StartScrapeRun();
        var seed = Enumerable.Range(0, 10_000)
            .Select(index => (
                Key: $"seed:{index:D5}",
                Json: new byte[] { 1, 2, 3, 4 },
                ETag: $"\"{index:D5}\""))
            .ToArray();
        metaDb.BulkSetCachedResponses(seed);
        metaDb.CompleteScrapeRun(
            scrapeId,
            1,
            1,
            1,
            1);
        metaDb.PublishScrapeRun(
            scrapeId,
            promoteCachedResponses: false);
        var publicationId =
            metaDb.GetPublicationPointerState()
                .CurrentPublicationId!.Value;
        var durations = new List<double>();

        for (var index = 0; index < 10; index++)
        {
            var json = Encoding.UTF8.GetBytes(
                $"{{\"variant\":{index}}}");
            var stopwatch = Stopwatch.StartNew();
            var stored = metaDb.TrySetCurrentCachedResponse(
                publicationId,
                $"public-route:/api/rankings/overview?pageSize={25 + index}",
                json,
                ResponseCacheService.ComputeETag(json));
            stopwatch.Stop();
            Assert.NotNull(stored);
            durations.Add(
                stopwatch.Elapsed.TotalMilliseconds);
        }

        durations.Sort();
        var p50 = durations[durations.Count / 2];
        var p95 = Percentile95(durations);
        _output.WriteLine(
            "dataset=postgres17-current-publication-cache cacheRows=10000 payloadBytes={0} samples={1} writeP50Ms={2:F3} writeP95Ms={3:F3}",
            Encoding.UTF8.GetByteCount(
                "{\"variant\":0}"),
            durations.Count,
            p50,
            p95);
        Assert.True(
            p95 < 500,
            $"Lazy write p95 {p95:F3}ms exceeded 500ms.");
    }

    private static double Percentile95(
        IReadOnlyList<double> sorted) =>
        Percentile(sorted, 0.95);

    private static double Percentile(
        IReadOnlyList<double> sorted,
        double percentile) =>
        sorted[Math.Max(
            0,
            (int)Math.Ceiling(
                sorted.Count * percentile)
            - 1)];
}
