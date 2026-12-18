namespace FSTService.Sync.Offline;

/// <summary>Global offline sync options; safely disabled by default.</summary>
public sealed class OfflineSyncOptions
{
    public const string Section = "Sync:Offline";
    public bool Enabled { get; set; }
    public string MinAppVersion { get; set; } = "0.1.0";
    public int MinIntervalSec { get; set; } = 300;
    public TimeSpan CacheRefreshInterval { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan StaleSnapshotLimit { get; set; } = TimeSpan.FromHours(12);
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromHours(6);
    public TimeSpan ProfilesInterval { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan BlobGracePeriod { get; set; } = TimeSpan.FromHours(24);
}

internal static class OfflineSyncRole
{
    internal static bool CanWrite(HostedWorkerMode mode,bool rolloutReadOnly) =>
        mode==HostedWorkerMode.FullWorker && !rolloutReadOnly;

    internal static bool RunsRefresher(HostedWorkerMode mode,bool rolloutReadOnly,bool enabled) =>
        enabled && (mode is HostedWorkerMode.ApiOnly or HostedWorkerMode.FrontendOnly or HostedWorkerMode.FullWorker || rolloutReadOnly);

    internal static bool RunsWorker(HostedWorkerMode mode,bool rolloutReadOnly,bool enabled) =>
        enabled && CanWrite(mode,rolloutReadOnly);

    internal static bool RunsBlobGc(HostedWorkerMode mode,bool rolloutReadOnly) =>
        CanWrite(mode,rolloutReadOnly);

    internal static void RegisterBlobGc(IServiceCollection services, HostedWorkerMode mode, bool rolloutReadOnly)
    {
        if (RunsBlobGc(mode, rolloutReadOnly))
            services.AddPublicationStartupGatedHostedService<OfflineBlobGcWorker>();
    }
}
