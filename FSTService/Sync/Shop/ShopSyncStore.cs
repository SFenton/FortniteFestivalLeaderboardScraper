using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Shop;

/// <summary>An immutable public view of the Item Shop synchronization ledger.</summary>
public sealed class ShopLedgerView
{
    internal ShopLedgerView(ShopSyncState state)
    {
        Epoch = state.Epoch;
        Revision = state.Revision;
        MinRetainedRevision = state.MinRetainedRevision;
        PublicationId = state.PublicationId;
        ManifestDigest = state.ManifestDigest;
        Items = state.Items.ToDictionary(
            pair => pair.Key,
            pair => pair.Value with { Offer = pair.Value.Offer.Clone() },
            StringComparer.Ordinal);
        Changes = state.Changes.ToArray();
        UpdatedAt = state.UpdatedAt;
    }

    public string Epoch { get; }
    public long Revision { get; }
    public long MinRetainedRevision { get; }
    public long? PublicationId { get; }
    public string ManifestDigest { get; }
    internal IReadOnlyDictionary<string, ShopSyncStoredItem> Items { get; }
    internal IReadOnlyList<ShopLedgerChange> Changes { get; }
    public DateTimeOffset? UpdatedAt { get; }
}

/// <summary>
/// Owns the single-file Item Shop synchronization ledger. Unlike the Songs
/// catalog, Item Shop legitimately rotates, shrinks, adds tracks mid-day, or
/// removes accidentally listed tracks, so every validated shop state (including
/// sharp drops or an empty shop) is faithfully recorded as upsert/remove deltas.
/// </summary>
public sealed class ShopSyncStore
{
    internal const int FormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RestatInterval =
        TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private readonly ShopSyncOptions _options;
    private readonly ILogger<ShopSyncStore> _log;
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _lastRestat;
    private DateTimeOffset _knownStateWrite;
    private long _knownStateLength = -1;
    private ShopLedgerView? _view;

    public ShopSyncStore(
        IOptions<ScraperOptions> scraperOptions,
        IOptions<ShopSyncOptions> shopOptions,
        ILogger<ShopSyncStore> log,
        TimeProvider? timeProvider = null)
        : this(
            scraperOptions.Value.DataDirectory,
            shopOptions.Value,
            log,
            timeProvider ?? TimeProvider.System)
    {
    }

    internal ShopSyncStore(
        string dataDirectory,
        ShopSyncOptions options,
        ILogger<ShopSyncStore> log,
        TimeProvider timeProvider)
    {
        _options = options;
        _log = log;
        _timeProvider = timeProvider;
        RootDirectory = Path.Combine(
            Path.GetFullPath(dataDirectory),
            "sync",
            "shop");
        StatePath = Path.Combine(RootDirectory, "state.json");
        TemporaryDirectory = Path.Combine(RootDirectory, "tmp");
        WriterLockPath = Path.Combine(RootDirectory, ".writer.lock");
        _view = LoadState() is { } state
            ? new ShopLedgerView(state)
            : null;
        _lastRestat = _timeProvider.GetUtcNow();
    }

    internal string RootDirectory { get; }
    internal string StatePath { get; }
    internal string TemporaryDirectory { get; }
    internal string WriterLockPath { get; }

    /// <summary>Gets the latest immutable ledger view, restatting at most every five seconds.</summary>
    public ShopLedgerView? GetView()
    {
        var now = _timeProvider.GetUtcNow();
        if (now - _lastRestat < RestatInterval)
            return _view;

        lock (_sync)
        {
            if (now - _lastRestat < RestatInterval)
                return _view;
            _lastRestat = now;
            RefreshFromDiskIfChanged();
            return _view;
        }
    }

    /// <summary>Acquires the exclusive writer lock without blocking.</summary>
    internal bool TryAcquireWriterLock(
        [NotNullWhen(true)] out ShopSyncWriterLease? lease)
    {
        try
        {
            Directory.CreateDirectory(RootDirectory);
            lease = new ShopSyncWriterLease(
                this,
                new FileStream(
                    WriterLockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1,
                    FileOptions.Asynchronous));
            return true;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            lease = null;
            return false;
        }
    }

    /// <summary>Loads or initializes the writer-owned mutable ledger.</summary>
    internal ShopSyncState LoadStateForWriter(
        ShopSyncWriterLease lease)
    {
        ValidateLease(lease);
        if (LoadState() is { } state)
            return state;

        return new ShopSyncState
        {
            Epoch = Guid.NewGuid().ToString("N"),
            UpdatedAt = _timeProvider.GetUtcNow(),
        };
    }

    /// <summary>
    /// Applies one whole-shop projection as one revision and atomically
    /// publishes it when offers or publication metadata changed, or on the
    /// initial materialization (including a validated empty shop).
    /// </summary>
    internal bool ApplySnapshot(
        ShopSyncWriterLease lease,
        ShopSyncState state,
        ShopWireSnapshot snapshot)
    {
        ValidateLease(lease);

        var next = snapshot.Items.ToDictionary(
            item => item.SongId,
            item => new ShopSyncStoredItem
            {
                Sha256 = item.Sha256,
                Offer = JsonSerializer.Deserialize<JsonElement>(
                    item.Utf8Json.Span,
                    JsonOptions).Clone(),
            },
            StringComparer.Ordinal);
        var changedIds = state.Items.Keys
            .Union(next.Keys, StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Where(songId =>
                !state.Items.TryGetValue(songId, out var previous)
                || !next.TryGetValue(songId, out var current)
                || previous.Sha256 != current.Sha256)
            .ToArray();
        var metaChanged =
            state.PublicationId != snapshot.PublicationId;
        var isInitial = state.Revision == 0;
        if (!isInitial && changedIds.Length == 0 && !metaChanged)
            return false;

        var now = _timeProvider.GetUtcNow();
        state.Revision++;
        foreach (var songId in changedIds)
        {
            state.Changes.Add(new ShopLedgerChange(
                state.Revision,
                next.ContainsKey(songId) ? "upsert" : "remove",
                songId,
                now));
        }

        if (changedIds.Length == 0)
        {
            state.Changes.Add(
                new ShopLedgerChange(
                    state.Revision,
                    "meta",
                    null,
                    now));
        }

        state.Items = next;
        state.PublicationId = snapshot.PublicationId;
        state.ManifestDigest = ComputeManifestDigest(next);
        state.UpdatedAt = now;
        CompactChanges(state);
        CommitState(lease, state);
        return true;
    }

    /// <summary>Atomically writes a writer-owned ledger.</summary>
    internal void CommitState(
        ShopSyncWriterLease lease,
        ShopSyncState state)
    {
        ValidateLease(lease);
        Directory.CreateDirectory(TemporaryDirectory);
        var temporary = Path.Combine(
            TemporaryDirectory,
            $"{Guid.NewGuid():N}.json");
        try
        {
            using (var stream = new FileStream(
                       temporary,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       16 * 1024,
                       FileOptions.Asynchronous))
            {
                JsonSerializer.Serialize(
                    stream,
                    state,
                    JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(
                temporary,
                StatePath,
                overwrite: true);
            lock (_sync)
            {
                _view = new ShopLedgerView(state);
                _lastRestat = _timeProvider.GetUtcNow();
                CaptureStateMarker();
            }
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    internal static string ComputeManifestDigest(
        IReadOnlyDictionary<string, ShopSyncStoredItem> items)
    {
        var text = new StringBuilder();
        foreach (var pair in items.OrderBy(
                     pair => pair.Key,
                     StringComparer.Ordinal))
        {
            text.Append(pair.Key)
                .Append('\t')
                .Append(pair.Value.Sha256)
                .Append('\n');
        }

        return Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(
                text.ToString())));
    }

    private ShopSyncState? LoadState()
    {
        try
        {
            using var stream = File.OpenRead(StatePath);
            var state = JsonSerializer
                .Deserialize<ShopSyncState>(
                    stream,
                    JsonOptions);
            if (state is null
                || state.FormatVersion != FormatVersion
                || string.IsNullOrWhiteSpace(state.Epoch))
            {
                _log.LogWarning(
                    "Shop sync state format is invalid; the ledger is unavailable.");
                return null;
            }

            CaptureStateMarker();
            return state;
        }
        catch (Exception exception)
            when (exception is FileNotFoundException
                or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception exception)
            when (exception is JsonException
                or IOException
                or UnauthorizedAccessException)
        {
            _log.LogWarning(
                exception,
                "Shop sync state could not be read; the ledger is unavailable.");
            return null;
        }
    }

    private void RefreshFromDiskIfChanged()
    {
        var info = new FileInfo(StatePath);
        if (!info.Exists)
        {
            _knownStateLength = -1;
            _knownStateWrite = default;
            _view = null;
            return;
        }

        var write = info.LastWriteTimeUtc;
        if (info.Length == _knownStateLength
            && write == _knownStateWrite)
        {
            return;
        }

        if (LoadState() is { } state)
            _view = new ShopLedgerView(state);
    }

    private void CaptureStateMarker()
    {
        var info = new FileInfo(StatePath);
        if (!info.Exists)
            return;
        _knownStateLength = info.Length;
        _knownStateWrite = info.LastWriteTimeUtc;
    }

    private void CompactChanges(ShopSyncState state)
    {
        var cutoff = _timeProvider.GetUtcNow() - _options.ChangeRetention;
        var prunedRevision = state.MinRetainedRevision;
        while (state.Changes.Count > _options.MaxChangeEntries
               || (state.Changes.Count > 0
                   && state.Changes[0].Timestamp < cutoff))
        {
            var removedRevision = state.Changes[0].Revision;
            while (state.Changes.Count > 0
                   && state.Changes[0].Revision == removedRevision)
            {
                state.Changes.RemoveAt(0);
            }

            prunedRevision = Math.Max(prunedRevision, removedRevision);
        }

        state.MinRetainedRevision = prunedRevision;
    }

    private void ValidateLease(ShopSyncWriterLease lease)
    {
        if (!ReferenceEquals(lease.Owner, this))
        {
            throw new InvalidOperationException(
                "Shop sync writer lease belongs to a different store.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }
}

internal sealed class ShopSyncWriterLease : IDisposable
{
    private readonly FileStream _stream;

    internal ShopSyncWriterLease(ShopSyncStore owner, FileStream stream)
    {
        Owner = owner;
        _stream = stream;
    }

    internal ShopSyncStore Owner { get; }

    public void Dispose() => _stream.Dispose();
}

internal sealed class ShopSyncState
{
    public int FormatVersion { get; set; } = ShopSyncStore.FormatVersion;
    public string Epoch { get; set; } = string.Empty;
    public long Revision { get; set; }
    public long MinRetainedRevision { get; set; }
    public long? PublicationId { get; set; }
    public string ManifestDigest { get; set; } = string.Empty;
    public Dictionary<string, ShopSyncStoredItem> Items { get; set; } =
        new(StringComparer.Ordinal);
    public List<ShopLedgerChange> Changes { get; set; } = [];
    public DateTimeOffset? UpdatedAt { get; set; }
}

internal sealed record ShopSyncStoredItem
{
    public string Sha256 { get; init; } = string.Empty;
    public JsonElement Offer { get; init; }
}

internal sealed record ShopLedgerChange(
    long Revision,
    string Kind,
    string? SongId,
    DateTimeOffset Timestamp);

internal sealed record ShopWireItem(
    string SongId,
    string Sha256,
    ReadOnlyMemory<byte> Utf8Json);

internal sealed record ShopWireSnapshot(
    long? PublicationId,
    IReadOnlyList<ShopWireItem> Items);
