using Microsoft.Extensions.Options;

namespace FSTService.Sync.Songs;

/// <summary>Wakes the songs projection writer when reads detect publication lag.</summary>
public interface ISongsSyncTrigger
{
    void Request(string reason);
}

/// <summary>Produces songs sync v1 deltas from the read-only ledger.</summary>
public sealed class SongsSyncDomainHandler : ISyncDomainHandler
{
    public const string DomainId = "songs";
    public const int SchemaVersion = 1;

    private readonly SongsSyncStore _store;
    private readonly SongsSyncOptions _options;
    private readonly ISongsSyncTrigger? _trigger;
    private readonly Func<long?>? _currentPublicationId;

    public SongsSyncDomainHandler(
        SongsSyncStore store,
        IOptions<SongsSyncOptions> options,
        ISongsSyncTrigger? trigger = null,
        Api.PublicationReadContextService? readContext = null)
    {
        _store = store;
        _options = options.Value;
        _trigger = trigger;
        _currentPublicationId = readContext is null
            ? null
            : () => readContext.GetPointers().CurrentPublicationId;
    }

    internal SongsSyncDomainHandler(
        SongsSyncStore store,
        SongsSyncOptions options,
        ISongsSyncTrigger? trigger,
        Func<long?> currentPublicationId)
    {
        _store = store;
        _options = options;
        _trigger = trigger;
        _currentPublicationId = currentPublicationId;
    }

    public SyncDomainResponse CreateResponse(SyncCursor cursor)
    {
        var view = _store.GetView();
        if (!_options.Enabled
            || view is null
            || view.Items.Count == 0)
        {
            return new SyncDomainResponse(
                DomainId,
                SchemaVersion,
                view?.Epoch ?? string.Empty,
                view?.Revision ?? 0,
                new SongsSyncDomainPayload(
                    SchemaVersion,
                    "unavailable",
                    null,
                    null,
                    null,
                    0,
                    string.Empty,
                    false,
                    [],
                    []),
                CursorAvailable: false);
        }

        var currentPublicationId = _currentPublicationId?.Invoke();
        if (currentPublicationId.HasValue
            && (!view.PublicationId.HasValue
                || view.PublicationId.Value < currentPublicationId.Value))
        {
            _trigger?.Request("read-lag");
        }

        var reset = !cursor.TryGetRevision(
                        DomainId,
                        view.Epoch,
                        out var sinceRevision)
                    || sinceRevision < view.MinRetainedRevision
                    || sinceRevision > view.Revision;
        var changes = view.Changes
            .Where(change => reset || change.Revision > sinceRevision)
            .OrderBy(change => change.Revision)
            .ThenBy(
                change => change.SongId,
                StringComparer.Ordinal)
            .ToArray();
        if (!reset)
        {
            var changedCount = changes
                .Where(change => change.SongId is not null)
                .Select(change => change.SongId)
                .Distinct(StringComparer.Ordinal)
                .Count();
            if (changedCount
                > _options.MaxResetRatio * view.Items.Count)
            {
                reset = true;
            }
        }

        IReadOnlyList<SongsSyncItemResponse> items;
        IReadOnlyList<string> removed;
        if (reset)
        {
            items = view.Items.Values
                .OrderBy(
                    item => item.Song.GetProperty("songId")
                        .GetString(),
                    StringComparer.Ordinal)
                .Select(ToResponse)
                .ToArray();
            removed = [];
        }
        else
        {
            var finalChanges = new Dictionary<
                string,
                SongsLedgerChange>(
                StringComparer.Ordinal);
            foreach (var change in changes)
            {
                if (change.SongId is not null)
                    finalChanges[change.SongId] = change;
            }

            items = finalChanges
                .Where(pair => pair.Value.Kind == "upsert")
                .Select(pair => view.Items.TryGetValue(
                    pair.Key,
                    out var item)
                    ? ToResponse(item)
                    : null)
                .Where(item => item is not null)
                .Cast<SongsSyncItemResponse>()
                .OrderBy(item => item.SongId, StringComparer.Ordinal)
                .ToArray();
            removed = finalChanges
                .Where(pair => pair.Value.Kind == "remove")
                .Select(pair => pair.Key)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        var position =
            $"{view.Epoch}.{view.Revision}";
        return new SyncDomainResponse(
            DomainId,
            SchemaVersion,
            view.Epoch,
            view.Revision,
            new SongsSyncDomainPayload(
                SchemaVersion,
                "ready",
                position,
                view.PublicationId,
                view.CurrentSeason,
                view.Items.Count,
                view.ManifestDigest,
                reset,
                items,
                removed));
    }

    private static SongsSyncItemResponse ToResponse(
        SongsSyncStoredItem item) =>
        new(
            item.Song.GetProperty("songId").GetString()!,
            item.Sha256,
            item.Song.Clone());
}

/// <summary>Exact songs v1 domain payload.</summary>
public sealed record SongsSyncDomainPayload(
    int SchemaVersion,
    string Status,
    string? Position,
    long? PublicationId,
    int? CurrentSeason,
    int TotalCount,
    string ManifestDigest,
    bool Reset,
    IReadOnlyList<SongsSyncItemResponse> Items,
    IReadOnlyList<string> Removed);

/// <summary>One lossless public song object in a songs sync payload.</summary>
public sealed record SongsSyncItemResponse(
    string SongId,
    string Sha256,
    System.Text.Json.JsonElement Song);
