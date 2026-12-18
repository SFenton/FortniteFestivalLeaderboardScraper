using FSTService.Persistence;

namespace FSTService.Sync.Offline;

/// <summary>Returns currently active global shard references for shared GC.</summary>
public sealed class OfflineGlobalBlobReferenceSource(OfflineSyncRepository repository) : IOfflineBlobReferenceSource
{
    public Task<IReadOnlySet<string>> GetReferencedSha256sAsync(CancellationToken ct) => repository.GetReferencedAsync(ct);
}
