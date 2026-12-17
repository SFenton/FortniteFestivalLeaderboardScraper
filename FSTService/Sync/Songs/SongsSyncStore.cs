using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FSTService.Api;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Songs;

/// <summary>An immutable public view of the songs synchronization ledger.</summary>
public sealed class SongsLedgerView
{
    internal SongsLedgerView(SongsSyncState state)
    {
        Epoch = state.Epoch;
        Revision = state.Revision;
        MinRetainedRevision = state.MinRetainedRevision;
        PublicationId = state.PublicationId;
        CurrentSeason = state.CurrentSeason;
        ManifestDigest = state.ManifestDigest;
        Items = state.Items.ToDictionary(
            pair => pair.Key,
            pair => pair.Value with { Song = pair.Value.Song.Clone() },
            StringComparer.Ordinal);
        Changes = state.Changes.ToArray();
        UpdatedAt = state.UpdatedAt;
    }

    public string Epoch { get; }
    public long Revision { get; }
    public long MinRetainedRevision { get; }
    public long? PublicationId { get; }
    public int? CurrentSeason { get; }
    public string ManifestDigest { get; }
    internal IReadOnlyDictionary<string, SongsSyncStoredItem> Items
    { get; }
    internal IReadOnlyList<SongsLedgerChange> Changes { get; }
    public DateTimeOffset? UpdatedAt { get; }
}

/// <summary>
/// Owns the single-file songs synchronization ledger. API readers only restat
/// this store; projection writers hold the cross-process lease before mutation.
/// </summary>
public sealed class SongsSyncStore
{
    internal const int FormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RestatInterval =
        TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private readonly SongsSyncOptions _options;
    private readonly ILogger<SongsSyncStore> _log;
    private readonly TimeProvider _timeProvider;
    private DateTimeOffset _lastRestat;
    private DateTimeOffset _knownStateWrite;
    private long _knownStateLength = -1;
    private SongsLedgerView? _view;

    public SongsSyncStore(
        IOptions<ScraperOptions> scraperOptions,
        IOptions<SongsSyncOptions> songsOptions,
        ILogger<SongsSyncStore> log,
        TimeProvider? timeProvider = null)
        : this(
            scraperOptions.Value.DataDirectory,
            songsOptions.Value,
            log,
            timeProvider ?? TimeProvider.System)
    {
    }

    internal SongsSyncStore(
        string dataDirectory,
        SongsSyncOptions options,
        ILogger<SongsSyncStore> log,
        TimeProvider timeProvider)
    {
        _options = options;
        _log = log;
        _timeProvider = timeProvider;
        RootDirectory = Path.Combine(
            Path.GetFullPath(dataDirectory),
            "sync",
            "songs");
        StatePath = Path.Combine(RootDirectory, "state.json");
        TemporaryDirectory = Path.Combine(RootDirectory, "tmp");
        WriterLockPath = Path.Combine(RootDirectory, ".writer.lock");
        _view = LoadState() is { } state
            ? new SongsLedgerView(state)
            : null;
        _lastRestat = _timeProvider.GetUtcNow();
    }

    internal string RootDirectory { get; }
    internal string StatePath { get; }
    internal string TemporaryDirectory { get; }
    internal string WriterLockPath { get; }

    /// <summary>Gets the latest immutable ledger view, restatting at most every five seconds.</summary>
    public SongsLedgerView? GetView()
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
        [NotNullWhen(true)] out SongsSyncWriterLease? lease)
    {
        try
        {
            Directory.CreateDirectory(RootDirectory);
            lease = new SongsSyncWriterLease(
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
    internal SongsSyncState LoadStateForWriter(
        SongsSyncWriterLease lease)
    {
        ValidateLease(lease);
        if (LoadState() is { } state)
            return state;

        return new SongsSyncState
        {
            Epoch = Guid.NewGuid().ToString("N"),
            UpdatedAt = _timeProvider.GetUtcNow(),
        };
    }

    /// <summary>
    /// Applies one whole-catalog projection as one revision and atomically
    /// publishes it when content or publication metadata changed.
    /// </summary>
    internal bool ApplySnapshot(
        SongsSyncWriterLease lease,
        SongsSyncState state,
        SongsWireSnapshot snapshot)
    {
        ValidateLease(lease);
        if (state.Items.Count > 0
            && (snapshot.Items.Count == 0
                || snapshot.Items.Count * 2L < state.Items.Count))
        {
            _log.LogWarning(
                "Songs sync catalog collapse guard is active. Count={Count}; Existing={Existing}; the prior ledger was retained.",
                snapshot.Items.Count,
                state.Items.Count);
            return false;
        }

        var next = snapshot.Items.ToDictionary(
            item => item.SongId,
            item => new SongsSyncStoredItem
            {
                Sha256 = item.Sha256,
                Song = JsonSerializer.Deserialize<JsonElement>(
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
            state.PublicationId != snapshot.PublicationId
            || state.CurrentSeason != snapshot.CurrentSeason;
        if (changedIds.Length == 0 && !metaChanged)
            return false;

        var now = _timeProvider.GetUtcNow();
        state.Revision++;
        foreach (var songId in changedIds)
        {
            state.Changes.Add(new SongsLedgerChange(
                state.Revision,
                next.ContainsKey(songId) ? "upsert" : "remove",
                songId,
                now));
        }

        if (changedIds.Length == 0)
        {
            state.Changes.Add(
                new SongsLedgerChange(
                    state.Revision,
                    "meta",
                    null,
                    now));
        }

        state.Items = next;
        state.PublicationId = snapshot.PublicationId;
        state.CurrentSeason = snapshot.CurrentSeason;
        state.ManifestDigest = ComputeManifestDigest(
            next);
        state.UpdatedAt = now;
        CompactChanges(state);
        CommitState(lease, state);
        return true;
    }

    /// <summary>Atomically writes a writer-owned ledger.</summary>
    internal void CommitState(
        SongsSyncWriterLease lease,
        SongsSyncState state)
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
                _view = new SongsLedgerView(state);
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
        IReadOnlyDictionary<string, SongsSyncStoredItem> items)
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

    private SongsSyncState? LoadState()
    {
        try
        {
            using var stream = File.OpenRead(StatePath);
            var state = JsonSerializer
                .Deserialize<SongsSyncState>(
                    stream,
                    JsonOptions);
            if (state is null
                || state.FormatVersion != FormatVersion
                || string.IsNullOrWhiteSpace(state.Epoch))
            {
                _log.LogWarning(
                    "Songs sync state format is invalid; the ledger is unavailable.");
                return null;
            }

            CaptureStateMarker();
            return state;
        }
        catch (Exception exception)
            when (exception is JsonException)
        {
            _log.LogWarning(
                exception,
                "Songs sync state is corrupt; the ledger is unavailable.");
            return null;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            if (exception is not FileNotFoundException
                and not DirectoryNotFoundException)
            {
                _log.LogWarning(
                    exception,
                    "Songs sync state is unavailable.");
            }

            CaptureStateMarker();
            return null;
        }
    }

    private void RefreshFromDiskIfChanged()
    {
        try
        {
            var info = new FileInfo(StatePath);
            if (info.LastWriteTimeUtc
                    == _knownStateWrite.UtcDateTime
                && info.Length == _knownStateLength)
            {
                return;
            }
        }
        catch (Exception exception)
            when (exception is FileNotFoundException
                or DirectoryNotFoundException)
        {
            CaptureStateMarker();
            _view = null;
            return;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            return;
        }

        var state = LoadState();
        if (state is not null)
            _view = new SongsLedgerView(state);
    }

    private void CaptureStateMarker()
    {
        try
        {
            var info = new FileInfo(StatePath);
            _knownStateWrite = info.LastWriteTimeUtc;
            _knownStateLength = info.Length;
        }
        catch (Exception exception)
            when (exception is FileNotFoundException
                or DirectoryNotFoundException)
        {
            _knownStateWrite = DateTimeOffset.MinValue;
            _knownStateLength = -1;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            _log.LogDebug(
                exception,
                "Could not refresh the songs sync state marker.");
        }
    }

    private void CompactChanges(SongsSyncState state)
    {
        var oldest = _timeProvider.GetUtcNow()
                     - _options.ChangeRetention;
        var groups = state.Changes
            .GroupBy(change => change.Revision)
            .OrderBy(group => group.Key)
            .Select(group => group.ToArray())
            .ToList();
        while (groups.Count > 0
               && groups[0][0].OccurredAt < oldest)
        {
            groups.RemoveAt(0);
        }

        while (groups.Sum(group => group.Length)
               > Math.Max(0, _options.MaxChangeEntries)
               && groups.Count > 0)
        {
            groups.RemoveAt(0);
        }

        state.Changes = groups
            .SelectMany(group => group)
            .OrderBy(change => change.Revision)
            .ToList();
        state.MinRetainedRevision = groups.Count == 0
            ? state.Revision
            : groups[0][0].Revision - 1;
    }

    private void ValidateLease(SongsSyncWriterLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!ReferenceEquals(lease.Owner, this)
            || lease.IsDisposed)
        {
            throw new InvalidOperationException(
                "Songs sync mutation requires this store's active writer lease.");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Owns the cross-process songs sync writer lock.</summary>
internal sealed class SongsSyncWriterLease : IDisposable
{
    private readonly FileStream _stream;
    private int _disposed;

    internal SongsSyncWriterLease(
        SongsSyncStore owner,
        FileStream stream)
    {
        Owner = owner;
        _stream = stream;
    }

    internal SongsSyncStore Owner { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _stream.Dispose();
    }
}

internal sealed class SongsSyncState
{
    public int FormatVersion { get; set; } =
        SongsSyncStore.FormatVersion;
    public string Epoch { get; set; } = string.Empty;
    public long Revision { get; set; }
    public long MinRetainedRevision { get; set; }
    public long? PublicationId { get; set; }
    public int? CurrentSeason { get; set; }
    public string ManifestDigest { get; set; } = string.Empty;
    public Dictionary<string, SongsSyncStoredItem> Items { get; set; } =
        new(StringComparer.Ordinal);
    public List<SongsLedgerChange> Changes { get; set; } = [];
    public DateTimeOffset? UpdatedAt { get; set; }
}

internal sealed record SongsSyncStoredItem
{
    public string Sha256 { get; init; } = string.Empty;
    public JsonElement Song { get; init; }
}

internal sealed record SongsLedgerChange(
    long Revision,
    string Kind,
    string? SongId,
    DateTimeOffset OccurredAt);
