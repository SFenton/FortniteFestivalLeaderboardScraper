namespace FSTService.Sync.Offline;

public sealed record OfflineShard(string Key, string Sha256, int WireBytes, int RawBytes, int Rows);
public sealed record OfflineLedgerChange(long Revision, string[] Changed, string[] Removed);
public sealed record OfflineManifest(int Epoch, long Revision, long PublicationId, int DirEpoch, OfflineShard[] Shards, OfflineLedgerChange[] Ledger);
public sealed record OfflineSyncState(int LedgerEpoch, int DirEpoch, int FormatVersion, long? ProfilesPublicationId,
    int? ProfilesDirEpoch, DateTimeOffset? ProfilesBuiltAt, long? LastBuildPublicationId, string? LastBuildFingerprint,
    double? DeadOrdinalRatio);

/// <summary>Immutable atomic manifest cache snapshot.</summary>
public sealed record OfflineSyncSnapshot(OfflineSyncState? State, IReadOnlyDictionary<string, OfflineManifest> Manifests,
    string? SubjectsPosition, DateTimeOffset? UpdatedAt, bool RefreshFailed = false)
{
    public static OfflineSyncSnapshot Empty { get; } = new(null, new Dictionary<string, OfflineManifest>(StringComparer.Ordinal), null, null);
}
