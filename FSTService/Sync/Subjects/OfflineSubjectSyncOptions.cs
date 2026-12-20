namespace FSTService.Sync.Subjects;

/// <summary>Full-worker subject queue concurrency and cadence.</summary>
public sealed class OfflineSubjectSyncOptions
{
    public const string Section = "FSTService:OfflineSync:Subjects";
    public int BatchSize { get; set; } = 32;
    public int MaxConcurrency { get; set; } = 4;
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan PointerInterval { get; set; } = TimeSpan.FromSeconds(5);
}
