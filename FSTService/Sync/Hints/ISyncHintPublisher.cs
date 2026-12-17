namespace FSTService.Sync.Hints;

/// <summary>Requests a coalesced synchronization hint broadcast.</summary>
public interface ISyncHintPublisher
{
    void Notify(string reason);
}

/// <summary>No-op publisher used by process roles that do not host hint pushes.</summary>
internal sealed class NullSyncHintPublisher : ISyncHintPublisher
{
    public void Notify(string reason)
    {
    }
}
