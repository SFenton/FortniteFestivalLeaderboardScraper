using Microsoft.Extensions.Options;

namespace FSTService.Sync.Artwork;

/// <summary>Produces the artwork v1 domain fragment from the mirror snapshot.</summary>
public sealed class ArtworkSyncDomainHandler
    : ISyncDomainHandler
{
    public const string DomainId = "artwork";
    public const int SchemaVersion = 1;

    private readonly ArtworkSyncStore _store;
    private readonly ArtworkSyncOptions _options;

    public ArtworkSyncDomainHandler(
        ArtworkSyncStore store,
        IOptions<ArtworkSyncOptions> options)
    {
        _store = store;
        _options = options.Value;
    }

    public SyncDomainResponse CreateResponse(SyncCursor cursor)
    {
        var snapshot = _store.GetSnapshot();
        var sinceRevision = -1L;
        var reset = !_options.Enabled
                    || !cursor.TryGetRevision(
                        DomainId,
                        snapshot.Epoch,
                        out sinceRevision)
                    || sinceRevision < snapshot.MinRetainedRevision
                    || sinceRevision > snapshot.Revision;
        IReadOnlyList<ArtworkSyncItemResponse> items;
        IReadOnlyList<string> removed;
        if (reset)
        {
            sinceRevision = snapshot.Revision;
            items = snapshot.Items.Values
                .OrderBy(item => item.SongId,
                    StringComparer.Ordinal)
                .Select(ToResponse)
                .ToArray();
            removed = [];
        }
        else
        {
            var finalChanges =
                new Dictionary<string, ArtworkSyncChange>(
                    StringComparer.Ordinal);
            foreach (var change in snapshot.Changes
                         .Where(change =>
                             change.Revision > sinceRevision)
                         .OrderBy(change => change.Revision))
            {
                finalChanges[change.SongId] = change;
            }

            items = finalChanges
                .Where(pair => pair.Value.Kind == "upsert")
                .Select(pair => snapshot.Items.TryGetValue(
                    pair.Key,
                    out var item)
                    ? ToResponse(item)
                    : null)
                .Where(item => item is not null)
                .Cast<ArtworkSyncItemResponse>()
                .OrderBy(item => item.SongId,
                    StringComparer.Ordinal)
                .ToArray();
            removed = finalChanges
                .Where(pair => pair.Value.Kind == "remove")
                .Select(pair => pair.Key)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        var payload = new ArtworkSyncDomainPayload(
            SchemaVersion,
            !_options.Enabled
                ? "unavailable"
                : snapshot.InitialPassComplete
                    ? "ready"
                    : "partial",
                snapshot.CatalogCount,
                Math.Min(snapshot.CatalogCount, snapshot.Items.Count),
            reset,
            items,
            removed,
            $"{snapshot.Epoch}.{snapshot.Revision}");
        return new SyncDomainResponse(
            DomainId,
            SchemaVersion,
            snapshot.Epoch,
            snapshot.Revision,
            payload);
    }

    private static ArtworkSyncItemResponse ToResponse(
        ArtworkSyncItem item) =>
        new(
            item.SongId,
            item.Raw,
            item.Sha256,
            item.Bytes,
            item.ContentType,
            $"/api/sync/artwork/{item.Sha256}");
}

/// <summary>Exact artwork v1 domain payload.</summary>
public sealed record ArtworkSyncDomainPayload(
    int SchemaVersion,
    string Status,
    int TotalCount,
    int ReadyCount,
    bool Reset,
    IReadOnlyList<ArtworkSyncItemResponse> Items,
    IReadOnlyList<string> Removed,
    string Position);

/// <summary>One immutable artwork object advertised to a sync client.</summary>
public sealed record ArtworkSyncItemResponse(
    string SongId,
    string Raw,
    string Sha256,
    long Bytes,
    string ContentType,
    string Url);
