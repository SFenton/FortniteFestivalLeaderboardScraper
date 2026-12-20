using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Shop;

/// <summary>Wakes the Item Shop projection writer when reads detect lag.</summary>
public interface IShopSyncTrigger
{
    void Request(string reason);
}

/// <summary>Produces Item Shop sync v1 deltas from the read-only ledger.</summary>
public sealed class ShopSyncDomainHandler : ISyncDomainHandler
{
    public const string DomainId = "shop";
    public const int SchemaVersion = 1;

    private readonly ShopSyncStore _store;
    private readonly ShopSyncOptions _options;
    private readonly IShopSyncTrigger? _trigger;
    private readonly Func<long?>? _currentPublicationId;

    public ShopSyncDomainHandler(
        ShopSyncStore store,
        IOptions<ShopSyncOptions> options,
        IShopSyncTrigger? trigger = null,
        Api.PublicationReadContextService? readContext = null)
    {
        _store = store;
        _options = options.Value;
        _trigger = trigger;
        _currentPublicationId = readContext is null
            ? null
            : () => readContext.GetPointers().CurrentPublicationId;
    }

    internal ShopSyncDomainHandler(
        ShopSyncStore store,
        ShopSyncOptions options,
        IShopSyncTrigger? trigger,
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
        if (!_options.Enabled || view is null)
        {
            return new SyncDomainResponse(
                DomainId,
                SchemaVersion,
                view?.Epoch ?? string.Empty,
                view?.Revision ?? 0,
                new ShopSyncDomainPayload(
                    SchemaVersion,
                    "unavailable",
                    null,
                    null,
                    0,
                    string.Empty,
                    null,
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
        if (!reset && view.Items.Count > 0)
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

        IReadOnlyList<ShopSyncItemResponse> items;
        IReadOnlyList<string> removed;
        if (reset)
        {
            items = view.Items.Values
                .OrderBy(
                    item => item.Offer.GetProperty("songId")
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
                ShopLedgerChange>(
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
                .Cast<ShopSyncItemResponse>()
                .OrderBy(item => item.SongId, StringComparer.Ordinal)
                .ToArray();
            removed = finalChanges
                .Where(pair => pair.Value.Kind == "remove")
                .Select(pair => pair.Key)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        var position = $"{view.Epoch}.{view.Revision}";
        return new SyncDomainResponse(
            DomainId,
            SchemaVersion,
            view.Epoch,
            view.Revision,
            new ShopSyncDomainPayload(
                SchemaVersion,
                "ready",
                position,
                view.PublicationId,
                view.Items.Count,
                view.ManifestDigest,
                view.UpdatedAt?.ToString("O"),
                reset,
                items,
                removed));
    }

    private static ShopSyncItemResponse ToResponse(
        ShopSyncStoredItem item) =>
        new(
            item.Offer.GetProperty("songId").GetString()!,
            item.Sha256,
            item.Offer.Clone());
}

/// <summary>Exact Item Shop v1 domain payload.</summary>
public sealed record ShopSyncDomainPayload(
    int SchemaVersion,
    string Status,
    string? Position,
    long? PublicationId,
    int TotalCount,
    string ManifestDigest,
    string? LastUpdated,
    bool Reset,
    IReadOnlyList<ShopSyncItemResponse> Items,
    IReadOnlyList<string> Removed);

/// <summary>One lossless public shop offer object in a shop sync payload.</summary>
public sealed record ShopSyncItemResponse(
    string SongId,
    string Sha256,
    JsonElement Offer);
