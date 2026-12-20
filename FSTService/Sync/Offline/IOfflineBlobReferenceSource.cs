namespace FSTService.Sync.Offline;

/// <summary>Supplies live references for cross-workstream blob GC.</summary>
public interface IOfflineBlobReferenceSource
{
    Task<IReadOnlySet<string>> GetReferencedSha256sAsync(CancellationToken ct);
}
