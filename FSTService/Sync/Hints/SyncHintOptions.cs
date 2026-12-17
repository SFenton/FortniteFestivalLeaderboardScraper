namespace FSTService.Sync.Hints;

/// <summary>Connection and fan-out limits for receive-only sync hints.</summary>
public sealed class SyncHintOptions
{
    public const string Section = "Sync:Hints";

    public int MaxConnections { get; set; } = 50_000;
    public int MaxPerIp { get; set; } = 64;
    public int TargetSyncRps { get; set; } = 200;
}
