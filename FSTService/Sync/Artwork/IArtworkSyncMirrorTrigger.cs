namespace FSTService.Sync.Artwork;

/// <summary>Non-blocking wake-up contract for the artwork mirror.</summary>
public interface IArtworkSyncMirrorTrigger
{
    /// <summary>Requests one coalesced reconciliation pass.</summary>
    void TriggerReconcile();
}

/// <summary>Default no-op used when the current worker role does not host a mirror.</summary>
public sealed class NullArtworkSyncMirrorTrigger
    : IArtworkSyncMirrorTrigger
{
    public void TriggerReconcile()
    {
    }
}
