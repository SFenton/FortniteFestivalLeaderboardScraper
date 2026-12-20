namespace FSTService.Sync.Shop;

/// <summary>Configuration for the API-owned Item Shop synchronization ledger.</summary>
public sealed class ShopSyncOptions
{
    public const string Section = "Sync:Shop";

    public bool Enabled { get; set; } = true;
    public string MinAppVersion { get; set; } = "0.1.0";
    public int MaxChangeEntries { get; set; } = 20_000;
    public TimeSpan ChangeRetention { get; set; } =
        TimeSpan.FromDays(30);
    public TimeSpan RebuildDebounce { get; set; } =
        TimeSpan.FromSeconds(1);
    public TimeSpan RebuildMaxWait { get; set; } =
        TimeSpan.FromSeconds(5);
    public TimeSpan ReconcileInterval { get; set; } =
        TimeSpan.FromMinutes(5);
    public double MaxResetRatio { get; set; } = 0.75;
}
