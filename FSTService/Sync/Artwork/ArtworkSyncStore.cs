using System.Text.Json;
using Microsoft.Extensions.Options;

namespace FSTService.Sync.Artwork;

/// <summary>Immutable public view of the artwork mirror manifest.</summary>
public sealed class ArtworkSyncSnapshot
{
    internal ArtworkSyncSnapshot(
        ArtworkSyncManifest manifest)
    {
        Epoch = manifest.Epoch;
        Revision = manifest.Revision;
        MinRetainedRevision = manifest.MinRetainedRevision;
        CatalogCount = manifest.CatalogCount;
        InitialPassComplete = manifest.InitialPassComplete;
        NextPassAt = manifest.NextPassAt;
        Items = manifest.Items;
        Changes = manifest.Changes;
        PendingDeletes = manifest.PendingDeletes;
        Failures = manifest.Failures;
    }

    public string Epoch { get; }
    public long Revision { get; }
    public long MinRetainedRevision { get; }
    public int CatalogCount { get; }
    public bool InitialPassComplete { get; }
    public DateTimeOffset? NextPassAt { get; }
    internal IReadOnlyDictionary<string, ArtworkSyncItem> Items { get; }
    internal IReadOnlyList<ArtworkSyncChange> Changes { get; }
    internal IReadOnlyDictionary<string, ArtworkSyncPendingDelete>
        PendingDeletes { get; }
    internal IReadOnlyDictionary<string, ArtworkSyncFailure> Failures { get; }
}

/// <summary>A materialized artwork object eligible to be served.</summary>
public sealed record ArtworkSyncObject(
    string Sha256,
    string Path,
    string ContentType);

/// <summary>
/// Owns the versioned artwork manifest and immutable object store. A mirror
/// writer must hold <see cref="TryAcquireWriterLock"/> before mutating it.
/// </summary>
public sealed class ArtworkSyncStore
{
    internal const int FormatVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan RestatInterval =
        TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ArtworkSyncStore> _log;
    private DateTimeOffset _lastRestat;
    private DateTimeOffset _knownManifestWrite;
    private long _knownManifestLength = -1;
    private ArtworkSyncSnapshot _snapshot;

    public ArtworkSyncStore(
        IOptions<ScraperOptions> scraperOptions,
        IOptions<ArtworkSyncOptions> artworkOptions,
        ILogger<ArtworkSyncStore> log,
        TimeProvider? timeProvider = null)
        : this(
            scraperOptions.Value.DataDirectory,
            artworkOptions.Value,
            log,
            timeProvider ?? TimeProvider.System)
    {
    }

    internal ArtworkSyncStore(
        string dataDirectory,
        ArtworkSyncOptions options,
        ILogger<ArtworkSyncStore> log,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        _timeProvider = timeProvider;
        _log = log;
        RootDirectory = Path.Combine(
            Path.GetFullPath(dataDirectory),
            "sync",
            "artwork");
        ManifestPath = Path.Combine(RootDirectory, "manifest.json");
        ObjectDirectory = Path.Combine(RootDirectory, "objects");
        TemporaryDirectory = Path.Combine(RootDirectory, "tmp");
        WriterLockPath = Path.Combine(RootDirectory, ".writer.lock");
        OrphanGrace = options.OrphanGrace;
        Directory.CreateDirectory(ObjectDirectory);
        Directory.CreateDirectory(TemporaryDirectory);

        var manifest = LoadManifest() ?? CreateManifest();
        CaptureManifestMarker();
        _snapshot = Freeze(manifest);
        _lastRestat = _timeProvider.GetUtcNow();
    }

    internal string RootDirectory { get; }
    internal string ManifestPath { get; }
    internal string ObjectDirectory { get; }
    internal string TemporaryDirectory { get; }
    internal string WriterLockPath { get; }
    internal TimeSpan OrphanGrace { get; }

    /// <summary>Returns the latest atomically-published in-memory snapshot.</summary>
    public ArtworkSyncSnapshot GetSnapshot()
    {
        var now = _timeProvider.GetUtcNow();
        if (now - _lastRestat < RestatInterval)
            return _snapshot;

        lock (_sync)
        {
            if (now - _lastRestat < RestatInterval)
                return _snapshot;

            _lastRestat = now;
            RefreshFromDiskIfChanged();
            return _snapshot;
        }
    }

    /// <summary>Returns true and opens the exclusive cross-process writer lock.</summary>
    internal bool TryAcquireWriterLock(out IDisposable? writerLock)
    {
        try
        {
            writerLock = new FileStream(
                WriterLockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.Asynchronous);
            return true;
        }
        catch (IOException)
        {
            writerLock = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            writerLock = null;
            return false;
        }
    }

    /// <summary>Creates a mutable deep copy for a writer transaction.</summary>
    internal ArtworkSyncManifest CloneManifest()
    {
        var snapshot = GetSnapshot();
        return new ArtworkSyncManifest
        {
            FormatVersion = FormatVersion,
            Epoch = snapshot.Epoch,
            Revision = snapshot.Revision,
            MinRetainedRevision = snapshot.MinRetainedRevision,
            CatalogCount = snapshot.CatalogCount,
            InitialPassComplete = snapshot.InitialPassComplete,
            NextPassAt = snapshot.NextPassAt,
            Items = snapshot.Items.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with { },
                StringComparer.Ordinal),
            Changes = snapshot.Changes
                .Select(change => change with { })
                .ToList(),
            PendingDeletes = snapshot.PendingDeletes.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with { },
                StringComparer.Ordinal),
            Failures = snapshot.Failures.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with { },
                StringComparer.Ordinal),
        };
    }

    /// <summary>Atomically writes the manifest and swaps the public snapshot.</summary>
    internal void CommitManifest(ArtworkSyncManifest manifest)
    {
        Directory.CreateDirectory(TemporaryDirectory);
        var temporaryPath = Path.Combine(
            TemporaryDirectory,
            $"{Guid.NewGuid():N}.json");
        try
        {
            using (var stream = new FileStream(
                       temporaryPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None,
                       16 * 1024,
                       FileOptions.Asynchronous))
            {
                JsonSerializer.Serialize(
                    stream,
                    manifest,
                    JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(
                temporaryPath,
                ManifestPath,
                overwrite: true);
            var frozen = Freeze(manifest);
            lock (_sync)
            {
                _snapshot = frozen;
                _lastRestat = _timeProvider.GetUtcNow();
                CaptureManifestMarker();
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>Atomically stores already-validated object bytes.</summary>
    internal async Task WriteObjectAsync(
        string sha256,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var destination = Path.Combine(
            ObjectDirectory,
            $"{sha256}.img");
        if (File.Exists(destination))
            return;

        var temporaryPath = Path.Combine(
            TemporaryDirectory,
            $"{Guid.NewGuid():N}.img");
        try
        {
            await File.WriteAllBytesAsync(
                temporaryPath,
                bytes,
                cancellationToken);
            try
            {
                File.Move(temporaryPath, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>Checks whether a song object is current or within deletion grace.</summary>
    internal bool TryResolveObject(
        string sha256,
        out ArtworkSyncObject? artworkObject)
    {
        var snapshot = GetSnapshot();
        var referencedItem = snapshot.Items.Values
            .FirstOrDefault(item => string.Equals(
                item.Sha256,
                sha256,
                StringComparison.Ordinal));
        var pending = snapshot.PendingDeletes.TryGetValue(
                sha256,
                out var deleted)
            && deleted.RemoveNotBefore
                > _timeProvider.GetUtcNow()
            ? deleted
            : null;
        var contentType =
            referencedItem?.ContentType
            ?? pending?.ContentType;
        if (contentType is null)
        {
            artworkObject = null;
            return false;
        }

        var path = Path.Combine(
            ObjectDirectory,
            $"{sha256}.img");
        if (!File.Exists(path))
        {
            artworkObject = null;
            return false;
        }

        artworkObject = new ArtworkSyncObject(
            sha256,
            path,
            contentType);
        return true;
    }

    /// <summary>Deletes expired pending deletions and old stray object files.</summary>
    internal async Task CollectGarbageAsync(
        ArtworkSyncManifest manifest,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var expired = manifest.PendingDeletes
            .Where(pair => pair.Value.RemoveNotBefore <= now)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var sha256 in expired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = Path.Combine(
                ObjectDirectory,
                $"{sha256}.img");
            if (File.Exists(path))
                File.Delete(path);
            manifest.PendingDeletes.Remove(sha256);
        }

        var referenced = manifest.Items.Values
            .Select(item => item.Sha256)
            .Concat(manifest.PendingDeletes.Keys)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(
                     ObjectDirectory,
                     "*.img"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sha256 = Path.GetFileNameWithoutExtension(path);
            if (referenced.Contains(sha256))
                continue;
            if (new FileInfo(path).LastWriteTimeUtc
                <= (now - OrphanGrace).UtcDateTime)
            {
                File.Delete(path);
            }
        }

        await Task.CompletedTask;
    }

    private ArtworkSyncManifest? LoadManifest()
    {
        if (!File.Exists(ManifestPath))
            return null;

        try
        {
            using var stream = File.OpenRead(ManifestPath);
            var manifest = JsonSerializer.Deserialize<ArtworkSyncManifest>(
                stream,
                JsonOptions);
            if (manifest is not null
                && manifest.FormatVersion == FormatVersion
                && !string.IsNullOrWhiteSpace(manifest.Epoch))
            {
                return manifest;
            }

            _log.LogWarning(
                "Artwork sync manifest format is invalid; a new epoch will be created.");
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException
                or JsonException)
        {
            _log.LogWarning(
                exception,
                "Artwork sync manifest is unavailable or corrupt; a new epoch will be created.");
        }

        return null;
    }

    private void RefreshFromDiskIfChanged()
    {
        if (!File.Exists(ManifestPath))
            return;

        var information = new FileInfo(ManifestPath);
        if (information.LastWriteTimeUtc == _knownManifestWrite.UtcDateTime
            && information.Length == _knownManifestLength)
        {
            return;
        }

        var manifest = LoadManifest();
        if (manifest is null)
            return;
        _snapshot = Freeze(manifest);
        CaptureManifestMarker();
    }

    private void CaptureManifestMarker()
    {
        if (!File.Exists(ManifestPath))
        {
            _knownManifestWrite = DateTimeOffset.MinValue;
            _knownManifestLength = -1;
            return;
        }

        var information = new FileInfo(ManifestPath);
        _knownManifestWrite = information.LastWriteTimeUtc;
        _knownManifestLength = information.Length;
    }

    private static ArtworkSyncManifest CreateManifest() =>
        new()
        {
            FormatVersion = FormatVersion,
            Epoch = Guid.NewGuid().ToString("N"),
            Revision = 0,
            MinRetainedRevision = 0,
        };

    private static ArtworkSyncSnapshot Freeze(
        ArtworkSyncManifest manifest) =>
        new(new ArtworkSyncManifest
        {
            FormatVersion = manifest.FormatVersion,
            Epoch = manifest.Epoch,
            Revision = manifest.Revision,
            MinRetainedRevision = manifest.MinRetainedRevision,
            CatalogCount = manifest.CatalogCount,
            InitialPassComplete = manifest.InitialPassComplete,
            NextPassAt = manifest.NextPassAt,
            Items = manifest.Items.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with { },
                StringComparer.Ordinal),
            Changes = manifest.Changes
                .Select(change => change with { })
                .ToList(),
            PendingDeletes = manifest.PendingDeletes.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with { },
                StringComparer.Ordinal),
            Failures = manifest.Failures.ToDictionary(
                pair => pair.Key,
                pair => pair.Value with { },
                StringComparer.Ordinal),
        });
}

internal sealed class ArtworkSyncManifest
{
    public int FormatVersion { get; set; }
    public string Epoch { get; set; } = string.Empty;
    public long Revision { get; set; }
    public long MinRetainedRevision { get; set; }
    public int CatalogCount { get; set; }
    public bool InitialPassComplete { get; set; }
    public DateTimeOffset? NextPassAt { get; set; }
    public Dictionary<string, ArtworkSyncItem> Items { get; set; } =
        new(StringComparer.Ordinal);
    public List<ArtworkSyncChange> Changes { get; set; } = [];
    public Dictionary<string, ArtworkSyncPendingDelete>
        PendingDeletes { get; set; } =
        new(StringComparer.Ordinal);
    public Dictionary<string, ArtworkSyncFailure>
        Failures { get; set; } =
        new(StringComparer.Ordinal);
}

internal sealed record ArtworkSyncItem
{
    public string SongId { get; init; } = string.Empty;
    public string Raw { get; init; } = string.Empty;
    public string SourceUrl { get; init; } = string.Empty;
    public string Sha256 { get; init; } = string.Empty;
    public long Bytes { get; init; }
    public string ContentType { get; init; } = string.Empty;
    public string? ETag { get; init; }
    public DateTimeOffset? LastModifiedHeader { get; init; }
    public DateTimeOffset SourceLastModified { get; init; }
    public DateTimeOffset VerifiedAt { get; init; }
}

internal sealed record ArtworkSyncChange(
    long Revision,
    string Kind,
    string SongId,
    DateTimeOffset OccurredAt);

internal sealed record ArtworkSyncPendingDelete
{
    public string Sha256 { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public DateTimeOffset RemoveNotBefore { get; init; }
}

internal sealed record ArtworkSyncFailure
{
    public int Failures { get; init; }
    public DateTimeOffset NextRetryAt { get; init; }
    public string? SourceUrl { get; init; }
}
