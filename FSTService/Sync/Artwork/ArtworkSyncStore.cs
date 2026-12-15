using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private static readonly Regex ObjectFileNamePattern =
        new(
            "^[0-9a-f]{64}\\.img$",
            RegexOptions.CultureInvariant
            | RegexOptions.NonBacktracking);

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ArtworkSyncStore> _log;
    private readonly TimeSpan _downloadTimeout;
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
        _downloadTimeout = options.DownloadTimeout;
        TryEnsureDirectories();

        var manifest = LoadManifest() ?? CreateManifest();
        _snapshot = Freeze(manifest);
        _lastRestat = _timeProvider.GetUtcNow();
    }

    internal string RootDirectory { get; }
    internal string ManifestPath { get; }
    internal string ObjectDirectory { get; }
    internal string TemporaryDirectory { get; }
    internal string WriterLockPath { get; }
    internal TimeSpan OrphanGrace { get; }

    /// <summary>Raised only when a persisted epoch or revision changes.</summary>
    public event Action<ArtworkSyncSnapshot>? SnapshotChanged;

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
    internal bool TryAcquireWriterLock(
        [NotNullWhen(true)] out ArtworkSyncWriterLease? lease)
    {
        try
        {
            Directory.CreateDirectory(RootDirectory);
            var lockingDisabled =
                Environment.GetEnvironmentVariable(
                    "DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
            var enforced = !string.Equals(
                lockingDisabled,
                "1",
                StringComparison.OrdinalIgnoreCase)
                && !string.Equals(
                    lockingDisabled,
                    "true",
                    StringComparison.OrdinalIgnoreCase);
            lease = new ArtworkSyncWriterLease(
                this,
                enforced,
                new FileStream(
                    WriterLockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1,
                    FileOptions.Asynchronous));
            return true;
        }
        catch (IOException)
        {
            lease = null;
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            lease = null;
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
    internal void CommitManifest(
        ArtworkSyncWriterLease lease,
        ArtworkSyncManifest manifest)
    {
        ValidateLease(lease);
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
            SwapSnapshot(frozen);
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            throw;
        }
    }

    /// <summary>Atomically stores already-validated object bytes.</summary>
    internal async Task WriteObjectAsync(
        ArtworkSyncWriterLease lease,
        string sha256,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        ValidateLease(lease);
        Directory.CreateDirectory(ObjectDirectory);
        Directory.CreateDirectory(TemporaryDirectory);
        var destination = Path.Combine(
            ObjectDirectory,
            $"{sha256}.img");
        if (ObjectMatches(
                destination,
                sha256,
                bytes.LongLength))
        {
            return;
        }

        var temporaryPath = Path.Combine(
            TemporaryDirectory,
            $"{Guid.NewGuid():N}.img");
        try
        {
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous))
            {
                await stream.WriteAsync(
                    bytes,
                    cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(
                temporaryPath,
                destination,
                overwrite: true);
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            throw;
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
        ArtworkSyncWriterLease lease,
        ArtworkSyncManifest manifest,
        CancellationToken cancellationToken)
    {
        ValidateLease(lease);
        SweepTemporaryDirectory(lease);
        var now = _timeProvider.GetUtcNow();
        var referencedByItems = manifest.Items.Values
            .Select(item => item.Sha256)
            .ToHashSet(StringComparer.Ordinal);
        var expired = manifest.PendingDeletes
            .Where(pair => pair.Value.RemoveNotBefore <= now)
            .Select(pair => pair.Key)
            .ToArray();
        foreach (var sha256 in expired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (referencedByItems.Contains(sha256))
            {
                manifest.PendingDeletes.Remove(sha256);
                continue;
            }

            var path = Path.Combine(
                ObjectDirectory,
                $"{sha256}.img");
            if (TryDeleteFile(path))
            {
                manifest.PendingDeletes.Remove(sha256);
            }
        }

        var referenced = referencedByItems
            .Concat(manifest.PendingDeletes.Keys)
            .ToHashSet(StringComparer.Ordinal);
        if (!Directory.Exists(ObjectDirectory))
        {
            return;
        }

        foreach (var entry in new DirectoryInfo(ObjectDirectory)
                     .EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isReferencedFile =
                entry is FileInfo
                && ObjectFileNamePattern.IsMatch(entry.Name)
                && referenced.Contains(
                    Path.GetFileNameWithoutExtension(entry.Name));
            if (isReferencedFile)
            {
                continue;
            }

            if (entry.LastWriteTimeUtc
                <= (now - OrphanGrace).UtcDateTime)
            {
                if (entry is DirectoryInfo)
                {
                    TryDeleteDirectory(entry.FullName);
                }
                else
                {
                    TryDeleteFile(entry.FullName);
                }
            }
        }

        await Task.CompletedTask;
    }

    /// <summary>Removes abandoned temporary files under the writer lease.</summary>
    internal int SweepTemporaryDirectory(
        ArtworkSyncWriterLease lease)
    {
        ValidateLease(lease);
        if (!Directory.Exists(TemporaryDirectory))
            return 0;

        var now = _timeProvider.GetUtcNow();
        var maxAge = lease.Enforced
            ? TimeSpan.Zero
            : Max(
                TimeSpan.FromHours(1),
                _downloadTimeout > TimeSpan.FromTicks(
                    TimeSpan.MaxValue.Ticks / 4)
                    ? TimeSpan.MaxValue
                    : _downloadTimeout * 4);
        var cutoff = (now - maxAge).UtcDateTime;
        var removed = 0;
        foreach (var entry in new DirectoryInfo(TemporaryDirectory)
                     .EnumerateFileSystemInfos())
        {
            if (!lease.Enforced
                && entry.LastWriteTimeUtc > cutoff)
            {
                continue;
            }

            var deleted = entry is DirectoryInfo
                ? TryDeleteDirectory(entry.FullName)
                : TryDeleteFile(entry.FullName);
            if (deleted)
            {
                removed++;
            }
        }

        return removed;
    }

    /// <summary>Reloads the writer manifest without using the reader restat marker.</summary>
    internal ArtworkSyncManifest LoadManifestForWriter(
        ArtworkSyncWriterLease lease)
    {
        ValidateLease(lease);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                ArtworkSyncManifest? manifest;
                try
                {
                    using var stream = File.OpenRead(ManifestPath);
                    manifest = JsonSerializer
                        .Deserialize<ArtworkSyncManifest>(
                            stream,
                            JsonOptions);
                }
                catch (FileNotFoundException)
                {
                    manifest = CreateManifest();
                    PublishWriterManifest(manifest);
                    return manifest;
                }
                catch (DirectoryNotFoundException)
                {
                    manifest = CreateManifest();
                    PublishWriterManifest(manifest);
                    return manifest;
                }
                catch (JsonException exception)
                {
                    _log.LogWarning(
                        exception,
                        "Artwork sync manifest is corrupt and will be quarantined.");
                    QuarantineManifest();
                    manifest = CreateManifest();
                    PublishWriterManifest(manifest);
                    return manifest;
                }

                if (manifest is null
                    || manifest.FormatVersion != FormatVersion
                    || string.IsNullOrWhiteSpace(manifest.Epoch))
                {
                    _log.LogWarning(
                        "Artwork sync manifest format is invalid and will be quarantined.");
                    QuarantineManifest();
                    manifest = CreateManifest();
                }

                PublishWriterManifest(manifest);
                return manifest;
            }
            catch (Exception exception)
                when (exception is IOException
                    or UnauthorizedAccessException)
            {
                if (attempt >= 2)
                {
                    throw new ArtworkManifestUnavailableException(
                        "Artwork sync manifest could not be read by the writer.",
                        exception);
                }

                Thread.Sleep(50);
            }
        }
    }

    /// <summary>Returns available storage or an unbounded value when unavailable.</summary>
    internal long AvailableFreeBytes()
    {
        try
        {
            return new DriveInfo(RootDirectory).AvailableFreeSpace;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
            return long.MaxValue;
        }
    }

    private ArtworkSyncManifest? LoadManifest()
    {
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
                CaptureManifestMarker();
                return manifest;
            }

            _log.LogWarning(
                "Artwork sync manifest format is invalid; a new epoch will be created.");
        }
        catch (Exception exception)
            when (exception is JsonException)
        {
            _log.LogWarning(
                exception,
                "Artwork sync manifest is corrupt; a new in-memory epoch will be created.");
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            if (exception is FileNotFoundException
                or DirectoryNotFoundException)
            {
                CaptureManifestMarker();
            }
            else
            {
                _log.LogWarning(
                    exception,
                    "Artwork sync manifest is unavailable; a previous snapshot will be retained.");
            }
        }

        return null;
    }

    private void RefreshFromDiskIfChanged()
    {
        DateTime lastWriteTimeUtc;
        long length;
        try
        {
            var information = new FileInfo(ManifestPath);
            length = information.Length;
            lastWriteTimeUtc = information.LastWriteTimeUtc;
        }
        catch (Exception exception)
            when (exception is FileNotFoundException
                or DirectoryNotFoundException)
        {
            CaptureManifestMarker();
            return;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            return;
        }

        if (lastWriteTimeUtc
                == _knownManifestWrite.UtcDateTime
            && length == _knownManifestLength)
        {
            return;
        }

        var manifest = LoadManifest();
        if (manifest is null)
            return;
        SwapSnapshot(Freeze(manifest));
    }

    private void CaptureManifestMarker()
    {
        try
        {
            var information = new FileInfo(ManifestPath);
            var length = information.Length;
            var lastWriteTimeUtc =
                information.LastWriteTimeUtc;
            _knownManifestWrite = lastWriteTimeUtc;
            _knownManifestLength = length;
        }
        catch (Exception exception)
            when (exception is FileNotFoundException
                or DirectoryNotFoundException)
        {
            _knownManifestWrite = DateTimeOffset.MinValue;
            _knownManifestLength = -1;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            _log.LogDebug(
                exception,
                "Could not refresh the artwork sync manifest marker.");
        }
    }

    private void PublishWriterManifest(ArtworkSyncManifest manifest)
    {
        var frozen = Freeze(manifest);
        SwapSnapshot(frozen);
    }

    private void SwapSnapshot(ArtworkSyncSnapshot frozen)
    {
        var changed = false;
        lock (_sync)
        {
            changed = !string.Equals(
                          _snapshot.Epoch,
                          frozen.Epoch,
                          StringComparison.Ordinal)
                      || _snapshot.Revision != frozen.Revision;
            _snapshot = frozen;
            _lastRestat = _timeProvider.GetUtcNow();
            CaptureManifestMarker();
        }

        if (changed)
            SnapshotChanged?.Invoke(frozen);
    }

    private void QuarantineManifest()
    {
        File.Move(
            ManifestPath,
            Path.Combine(
                RootDirectory,
                "manifest.corrupt.json"),
            overwrite: true);
    }

    private void ValidateLease(ArtworkSyncWriterLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (!ReferenceEquals(lease.Owner, this)
            || lease.IsDisposed)
        {
            throw new InvalidOperationException(
                "Artwork sync mutation requires this store's active writer lease.");
        }
    }

    private bool ObjectMatches(
        string path,
        string expectedSha256,
        long expectedLength)
    {
        try
        {
            var information = new FileInfo(path);
            if (!information.Exists
                || information.Length != expectedLength)
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            var actual =
                Convert.ToHexStringLower(
                    SHA256.HashData(stream));
            return string.Equals(
                actual,
                expectedSha256,
                StringComparison.Ordinal);
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool TryDeleteFile(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                _log.LogWarning(
                    "Could not delete artwork sync file because the path is a directory: {Path}.",
                    path);
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            _log.LogWarning(
                exception,
                "Could not delete artwork sync file {Path}.",
                path);
            return false;
        }
    }

    private bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return true;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            _log.LogWarning(
                exception,
                "Could not delete artwork sync directory {Path}.",
                path);
            return false;
        }
    }

    private bool TryEnsureDirectories()
    {
        try
        {
            Directory.CreateDirectory(ObjectDirectory);
            Directory.CreateDirectory(TemporaryDirectory);
            return true;
        }
        catch (Exception exception)
            when (exception is IOException
                or UnauthorizedAccessException)
        {
            _log.LogWarning(
                exception,
                "Artwork sync storage directories are unavailable.");
            return false;
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) =>
        left >= right ? left : right;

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

/// <summary>Owns the exclusive writer lock for one artwork store.</summary>
internal sealed class ArtworkSyncWriterLease : IDisposable
{
    private readonly FileStream _stream;
    private int _disposed;

    internal ArtworkSyncWriterLease(
        ArtworkSyncStore owner,
        bool enforced,
        FileStream stream)
    {
        Owner = owner;
        Enforced = enforced;
        _stream = stream;
    }

    internal ArtworkSyncStore Owner { get; }
    internal bool Enforced { get; }
    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _stream.Dispose();
        }
    }
}

/// <summary>Signals that a writer must abort because the manifest is unreadable.</summary>
internal sealed class ArtworkManifestUnavailableException(
    string message,
    Exception innerException)
    : Exception(message, innerException);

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
