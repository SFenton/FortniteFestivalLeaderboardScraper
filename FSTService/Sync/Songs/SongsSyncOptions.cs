namespace FSTService.Sync.Songs;

/// <summary>Configuration for the API-owned songs synchronization ledger.</summary>
public sealed class SongsSyncOptions
{
    public const string Section = "Sync:Songs";

    public bool Enabled { get; set; } = true;
    public string MinAppVersion { get; set; } = "0.1.0";
    public int MaxChangeEntries { get; set; } = 20_000;
    public TimeSpan ChangeRetention { get; set; } =
        TimeSpan.FromDays(30);
    public TimeSpan RebuildDebounce { get; set; } =
        TimeSpan.FromSeconds(2);
    public TimeSpan RebuildMaxWait { get; set; } =
        TimeSpan.FromSeconds(10);
    public TimeSpan ReconcileInterval { get; set; } =
        TimeSpan.FromMinutes(5);
    public double MaxResetRatio { get; set; } = 0.6;
}
