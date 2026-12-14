namespace FSTService.Sync;

/// <summary>Configuration for the API-owned artwork synchronization mirror.</summary>
public sealed class ArtworkSyncOptions
{
    public const string Section = $"{ScraperOptions.Section}:ArtworkSync";

    public bool Enabled { get; set; } = true;
    public int MaxConcurrency { get; set; } = 3;
    public TimeSpan DownloadTimeout { get; set; } =
        TimeSpan.FromSeconds(30);
    public TimeSpan Interval { get; set; } =
        TimeSpan.FromMinutes(30);
    public TimeSpan InitialDelay { get; set; } =
        TimeSpan.FromSeconds(30);
    public TimeSpan OrphanGrace { get; set; } =
        TimeSpan.FromDays(7);
    public TimeSpan RevalidateInterval { get; set; } =
        TimeSpan.FromDays(7);
    public long MaxBytes { get; set; } = 8_388_608;
    public long MinFreeBytes { get; set; } = 1_073_741_824;
    public int MaxChangeEntries { get; set; } = 5_000;
    public TimeSpan ChangeRetention { get; set; } =
        TimeSpan.FromDays(30);
    public int BatchCommitSize { get; set; } = 25;
    public string[] AllowedSourceHosts { get; set; } =
        ["cdn2.unrealengine.com"];
}
