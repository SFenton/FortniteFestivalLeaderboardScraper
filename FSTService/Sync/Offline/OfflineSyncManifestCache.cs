using Microsoft.Extensions.Options;

namespace FSTService.Sync.Offline;

/// <summary>Holds an atomic offline manifest snapshot.</summary>
public sealed class OfflineSyncManifestCache(IOptions<OfflineSyncOptions> options, TimeProvider? timeProvider = null)
{
    private OfflineSyncSnapshot _current = OfflineSyncSnapshot.Empty;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    public OfflineSyncSnapshot Current => Volatile.Read(ref _current);
    public void Swap(OfflineSyncSnapshot snapshot) => Volatile.Write(ref _current, snapshot);
    public bool IsStale(OfflineSyncSnapshot snapshot) => snapshot.RefreshFailed || snapshot.UpdatedAt is null ||
        _time.GetUtcNow() - snapshot.UpdatedAt.Value > options.Value.StaleSnapshotLimit;
}
