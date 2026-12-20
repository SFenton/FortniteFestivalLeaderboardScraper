using FSTService.Persistence;
using FSTService.Scraping;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Sync.Offline;

/// <summary>Isolated read-only publication sources for the global builder.</summary>
public sealed class OfflineSyncSourceFactory : IDisposable
{
    private readonly NpgsqlDataSource _source;
    public MetaDatabase Meta { get; }
    public GlobalLeaderboardPersistence Global { get; }
    public IPathDataStore Paths { get; }
    public OfflineProfileSourceReader Profiles { get; }

    public OfflineSyncSourceFactory(NpgsqlDataSource source, ILoggerFactory logs, IOptions<ScraperOptions> scraper,
        IOptions<FeatureOptions> features, IOptions<BandRankHistoryOptions> bandOptions, IOptions<PublicationCommitOptions> publicationOptions,
        string? connectionString = null)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString ?? source.ConnectionString)
        { MaxPoolSize = 4, MinPoolSize = 0, ApplicationName = "fstworker-offline-sync" };
        settings["Options"] = "-c default_transaction_read_only=on -c statement_timeout=60s";
        _source = NpgsqlDataSource.Create(settings.ConnectionString);
        Meta = new MetaDatabase(_source, logs.CreateLogger<MetaDatabase>(), bandOptions, publicationOptions);
        var published = new FeatureOptions { UsePublishedScopeSources = true, UseSnapshotOverlayWorkerReaders = false };
        Global = new GlobalLeaderboardPersistence(Meta, logs, logs.CreateLogger<GlobalLeaderboardPersistence>(), _source, Options.Create(published));
        Global.InitializeReadOnly();
        Paths = new PathDataStore(_source, logs.CreateLogger<PathDataStore>(), scraper);
        Profiles = new OfflineProfileSourceReader(_source);
    }

    public void Dispose() { Global.Dispose(); _source.Dispose(); }
}
