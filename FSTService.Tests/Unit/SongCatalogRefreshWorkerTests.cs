using System.Net;
using System.Text;
using FortniteFestival.Core;
using FortniteFestival.Core.Persistence;
using FortniteFestival.Core.Services;
using FSTService.Persistence;
using FSTService.Sync.Artwork;
using FSTService.Tests.Helpers;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FSTService.Tests.Unit;

public sealed class SongCatalogRefreshWorkerTests
{
    [Fact]
    public async Task Exact_catalog_change_triggers_automatic_sweep_without_waiting()
    {
        var persistence = new SuccessfulCatalogPersistence(
            new Song
            {
                _title = "Original",
                track = new Track
                {
                    su = "song-a",
                    tt = "Original",
                    an = "Artist",
                },
            });
        var service = new FestivalService(
            persistence,
            CreateProviderClient());
        await service.InitializePersistedStateOnlyAsync();
        var trigger = new TestAutomaticPathGenerationTrigger();
        var artworkTrigger = new TestArtworkSyncMirrorTrigger();
        var worker = new SongCatalogRefreshWorker(
            service,
            null!,
            null!,
            null!,
            new FSTService.Api.SongsCacheService(),
            null!,
            null!,
            Options.Create(new ScraperOptions
            {
                EnableAutomaticPathGeneration = true,
                EnablePathGeneration = true,
            }),
            Options.Create(new JsonOptions()),
            new TestLogger<SongCatalogRefreshWorker>(),
            trigger,
            artworkTrigger);

        await worker.RefreshCatalogAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, trigger.TriggerCount);
        Assert.Equal(1, artworkTrigger.TriggerCount);
    }

    [Fact]
    public void Removed_only_catalog_change_wakes_artwork_mirror()
    {
        Assert.True(
            SongCatalogRefreshWorker
                .ShouldTriggerArtworkMirror(
                    added: 0,
                    changed: 0,
                    removed: 1));
        Assert.False(
            SongCatalogRefreshWorker
                .ShouldTriggerArtworkMirror(
                    added: 0,
                    changed: 0,
                    removed: 0));
    }

    [Fact]
    public async Task RefreshCatalogAsync_logs_busy_and_allows_next_interval_retry()
    {
        var persistence = new BusyCatalogPersistence();
        var service = new FestivalService(
            persistence,
            CreateProviderClient());
        var logger = new TestLogger<SongCatalogRefreshWorker>();
        var worker = new SongCatalogRefreshWorker(
            service,
            null!,
            null!,
            null!,
            null!,
            null!,
            null!,
            Options.Create(new ScraperOptions
            {
                EnablePathGeneration = false,
                EnableAutomaticPathGeneration = false,
            }),
            Options.Create(new JsonOptions()),
            logger);

        await worker.RefreshCatalogAsync(CancellationToken.None);
        await worker.RefreshCatalogAsync(CancellationToken.None);

        Assert.Equal(2, persistence.SaveAttempts);
        Assert.Empty(service.Songs);
        var deferred = logger.Entries
            .Where(static entry =>
                entry.Level == LogLevel.Warning
                && entry.Message.Contains(
                    "publication persistence is busy",
                    StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, deferred.Length);
        Assert.All(
            deferred,
            static entry =>
                Assert.IsType<SongCatalogPersistenceBusyException>(
                    entry.Exception));
        Assert.DoesNotContain(
            logger.Entries,
            static entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task InitializeAsync_surfaces_retryable_catalog_busy()
    {
        var persistence = new BusyCatalogPersistence();
        var service = new FestivalService(
            persistence,
            CreateProviderClient());

        await Assert.ThrowsAsync<SongCatalogPersistenceBusyException>(
            service.InitializeAsync);

        Assert.Equal(1, persistence.SaveAttempts);
        Assert.Empty(service.Songs);
    }

    [Fact]
    public void Exact_catalog_revision_detects_metadata_changes_without_count_change()
    {
        var changed = new SongCatalogSyncResult(
            providerRequestSucceeded: true,
            isExact: true,
            safetyMergeApplied: false,
            providerSongCount: 700,
            catalogSongCount: 700,
            droppedProviderObjectCount: 0,
            failureReason: null!,
            persistenceToken:
                new SongCatalogPersistenceToken(
                    12,
                    2,
                    "new-hash",
                    700));
        var unchanged = new SongCatalogSyncResult(
            providerRequestSucceeded: true,
            isExact: true,
            safetyMergeApplied: false,
            providerSongCount: 700,
            catalogSongCount: 700,
            droppedProviderObjectCount: 0,
            failureReason: null!,
            persistenceToken:
                new SongCatalogPersistenceToken(
                    11,
                    2,
                    "old-hash",
                    700));
        var inexact = new SongCatalogSyncResult(
            providerRequestSucceeded: true,
            isExact: false,
            safetyMergeApplied: true,
            providerSongCount: 650,
            catalogSongCount: 700,
            droppedProviderObjectCount: 1,
            failureReason: "partial",
            persistenceToken: null!);

        Assert.True(
            SongCatalogRefreshWorker
                .HasExactCatalogChanged(
                    "old-hash",
                    changed));
        Assert.False(
            SongCatalogRefreshWorker
                .HasExactCatalogChanged(
                    "old-hash",
                    unchanged));
        Assert.False(
            SongCatalogRefreshWorker
                .HasExactCatalogChanged(
                    "old-hash",
                    inexact));
    }

    [Fact]
    public void Catalog_change_set_counts_added_removed_and_changed_ids()
    {
        var before = SongCatalogSnapshotBuilder.Create(
        [
            CreateSong("song-a", "Alpha"),
            CreateSong("song-b", "Beta"),
        ]);
        var after = SongCatalogSnapshotBuilder.Create(
        [
            CreateSong("song-a", "Alpha changed"),
            CreateSong("song-c", "Gamma"),
        ]);

        var changes =
            SongCatalogSnapshotBuilder.ComputeChangeSet(
                before.CatalogJson,
                after.CatalogJson);

        Assert.Equal(1, changes.Added);
        Assert.Equal(1, changes.Removed);
        Assert.Equal(1, changes.Changed);
    }

    private static Song CreateSong(
        string songId,
        string title) =>
        new()
        {
            _title = title,
            track = new Track
            {
                su = songId,
                tt = title,
                an = "Artist",
            },
        };

    private static HttpClient CreateProviderClient(
        string? response = null) =>
        new(new ProviderHandler(response))
        {
            BaseAddress = new Uri(
                "https://fortnitecontent-website-prod07.ol.epicgames.com"),
        };

    private sealed class ProviderHandler(
        string? response = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    response ??
                    """
                    {
                      "song-a": {
                        "_title": "Alpha",
                        "track": {
                          "su": "song-a",
                          "tt": "Alpha",
                          "an": "Artist"
                        }
                      }
                    }
                    """,
                    Encoding.UTF8,
                    "application/json"),
            });
    }

    private sealed class BusyCatalogPersistence :
        IFestivalPersistence,
        IVersionedSongCatalogPersistence
    {
        public int SaveAttempts { get; private set; }

        public Task<IList<LeaderboardData>> LoadScoresAsync() =>
            Task.FromResult<IList<LeaderboardData>>([]);

        public Task SaveScoresAsync(IEnumerable<LeaderboardData> scores) =>
            Task.CompletedTask;

        public Task<IList<Song>> LoadSongsAsync() =>
            Task.FromResult<IList<Song>>([]);

        public Task SaveSongsAsync(IEnumerable<Song> songs) =>
            Task.CompletedTask;

        public Task<SongCatalogPersistenceToken> SaveSongsVersionedAsync(
            IEnumerable<Song> songs)
        {
            SaveAttempts++;
            return Task.FromException<SongCatalogPersistenceToken>(
                new SongCatalogPersistenceBusyException(
                    "Injected retryable publication contention."));
        }
    }

    private sealed class SuccessfulCatalogPersistence(
        params Song[] songs)
        : IFestivalPersistence, IVersionedSongCatalogPersistence
    {
        public Task<IList<LeaderboardData>> LoadScoresAsync() =>
            Task.FromResult<IList<LeaderboardData>>([]);

        public Task SaveScoresAsync(IEnumerable<LeaderboardData> scores) =>
            Task.CompletedTask;

        public Task<IList<Song>> LoadSongsAsync() =>
            Task.FromResult<IList<Song>>(songs);

        public Task SaveSongsAsync(IEnumerable<Song> songs) =>
            Task.CompletedTask;

        public Task<SongCatalogPersistenceToken>
            SaveSongsVersionedAsync(IEnumerable<Song> songs)
        {
            var persisted = songs.ToArray();
            var snapshot =
                SongCatalogSnapshotBuilder.Create(persisted);
            return Task.FromResult(
                new SongCatalogPersistenceToken(
                    1,
                    SongCatalogSnapshotBuilder.SchemaVersion,
                    snapshot.ContentHash,
                    persisted.Length));
        }
    }

    private sealed class TestAutomaticPathGenerationTrigger
        : IAutomaticPathGenerationTrigger
    {
        public int TriggerCount { get; private set; }

        public void TriggerSweep() => TriggerCount++;
    }

    private sealed class TestArtworkSyncMirrorTrigger
        : IArtworkSyncMirrorTrigger
    {
        public int TriggerCount { get; private set; }

        public void TriggerReconcile() => TriggerCount++;
    }
}
