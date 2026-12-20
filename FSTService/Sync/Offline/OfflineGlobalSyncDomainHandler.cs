using FSTService.Sync.Offline.Format;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Offline;

/// <summary>Common offline delta and non-ready state implementation.</summary>
public abstract class OfflineGlobalSyncDomainHandlerBase(string domain, OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options, int schemaVersion = 1) : ISyncDomainHandler
{
    public SyncDomainResponse CreateResponse(SyncCursor cursor) => CreateResponse(cursor, new SyncRequestState());

    public SyncDomainResponse CreateResponse(SyncCursor cursor, SyncRequestState state)
    {
        var snapshot = state.GetOrCreate(() => cache.Current);
        var config = options.Value;
        if (snapshot.RefreshFailed || (snapshot.UpdatedAt.HasValue && cache.IsStale(snapshot)))
            return NonReady(domain, "unavailable", 60, config.MinIntervalSec, schemaVersion);
        if (snapshot.State is null || !snapshot.Manifests.TryGetValue(domain, out var manifest) || manifest.Epoch != snapshot.State.LedgerEpoch)
            return NonReady(domain, "building", 30, config.MinIntervalSec, schemaVersion);
        var epoch = $"e{manifest.Epoch}";
        var min = manifest.Ledger.Length == 0 ? manifest.Revision : manifest.Ledger.Min(x => x.Revision);
        var reset = !cursor.TryGetRevision(domain, epoch, out var r) || r < 1 || r > manifest.Revision ||
                    r < min - 1 || manifest.Ledger.Length == 0;
        OfflineShard[] shards;
        string[] removed;
        if (reset) { shards = manifest.Shards; removed = []; }
        else if (r == manifest.Revision) { shards = []; removed = []; }
        else
        {
            var suffix = manifest.Ledger.Where(x => x.Revision > r).ToArray();
            var changed = suffix.SelectMany(x => x.Changed).ToHashSet(StringComparer.Ordinal);
            var deleted = suffix.SelectMany(x => x.Removed).ToHashSet(StringComparer.Ordinal);
            var current = manifest.Shards.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            shards = manifest.Shards.Where(x => changed.Contains(x.Key)).ToArray();
            removed = deleted.Except(current, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        }
        return new(domain, schemaVersion, epoch, manifest.Revision, new OfflineSyncManifestPayload(schemaVersion, "ready", reset, false,
            manifest.PublicationId, manifest.DirEpoch, $"{epoch}.{manifest.Revision}", config.MinIntervalSec, null, shards, removed));
    }

    private static SyncDomainResponse NonReady(string domain, string status, int retry, int minimum, int schemaVersion) =>
        new(domain, schemaVersion, status, 0, new OfflineSyncManifestPayload(schemaVersion, status, false, false, null, null, null, minimum, retry, [], []), false);
}

public sealed class OfflineMetaSyncDomainHandler(OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options) : OfflineGlobalSyncDomainHandlerBase("offline-meta", cache, options) { public const string DomainId = "offline-meta"; public const int SchemaVersion = 1; }
public sealed class OfflineDirSyncDomainHandler(OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options) : OfflineGlobalSyncDomainHandlerBase("offline-dir", cache, options) { public const string DomainId = "offline-dir"; public const int SchemaVersion = 1; }
public sealed class OfflineBoardsSyncDomainHandler(OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options) : OfflineGlobalSyncDomainHandlerBase("offline-boards", cache, options) { public const string DomainId = "offline-boards"; public const int SchemaVersion = 1; }
public sealed class OfflineBandboardsSyncDomainHandler(OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options) : OfflineGlobalSyncDomainHandlerBase("offline-bandboards", cache, options) { public const string DomainId = "offline-bandboards"; public const int SchemaVersion = 1; }
public sealed class OfflineRankingsSyncDomainHandler(OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options) : OfflineGlobalSyncDomainHandlerBase("offline-rankings", cache, options, SchemaVersion) { public const string DomainId = "offline-rankings"; public const int SchemaVersion = 2; }
public sealed class OfflineProfilesSyncDomainHandler(OfflineSyncManifestCache cache, IOptions<OfflineSyncOptions> options) : OfflineGlobalSyncDomainHandlerBase("offline-profiles", cache, options) { public const string DomainId = "offline-profiles"; public const int SchemaVersion = 1; }
