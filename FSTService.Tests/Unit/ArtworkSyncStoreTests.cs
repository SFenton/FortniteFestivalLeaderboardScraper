using System.Security.Cryptography;
using System.Text.Json;
using FSTService.Sync;
using FSTService.Sync.Artwork;
using Microsoft.Extensions.Logging.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class ArtworkSyncStoreTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SnapshotChanged_only_fires_for_epoch_or_revision_changes()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        var notifications = 0;
        store.SnapshotChanged += _ => notifications++;
        var manifest = store.CloneManifest();
        using var lease = AcquireLease(store);

        manifest.CatalogCount = 1;
        store.CommitManifest(lease, manifest);
        manifest.Revision++;
        store.CommitManifest(lease, manifest);

        Assert.Equal(1, notifications);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SweepTemporaryDirectory_applies_lease_cutoff(
        bool enforced)
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions
            {
                DownloadTimeout = TimeSpan.FromMinutes(30),
            },
            time);
        var freshFile = Path.Combine(
            store.TemporaryDirectory,
            "fresh.tmp");
        var oldFile = Path.Combine(
            store.TemporaryDirectory,
            "old.tmp");
        var oldDirectory = Path.Combine(
            store.TemporaryDirectory,
            "old");
        File.WriteAllText(freshFile, "fresh");
        File.WriteAllText(oldFile, "old");
        Directory.CreateDirectory(oldDirectory);
        File.WriteAllText(
            Path.Combine(oldDirectory, "child"),
            "old");
        SetLastWriteTimeUtc(
            freshFile,
            Now.AddMinutes(-5).UtcDateTime);
        var oldWriteTime = Now.AddHours(-3).UtcDateTime;
        SetLastWriteTimeUtc(oldFile, oldWriteTime);
        SetLastWriteTimeUtc(oldDirectory, oldWriteTime);
        using var lease = AcquireLease(store, enforced);

        store.SweepTemporaryDirectory(lease);

        Assert.Equal(
            !enforced,
            File.Exists(freshFile));
        Assert.False(File.Exists(oldFile));
        Assert.False(Directory.Exists(oldDirectory));
    }

    [Fact]
    public async Task CollectGarbage_keeps_failed_pending_delete_for_retry()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions
            {
                OrphanGrace = TimeSpan.FromDays(1),
            },
            time);
        var sha256 = new string('a', 64);
        var blockedPath = Path.Combine(
            store.ObjectDirectory,
            $"{sha256}.img");
        Directory.CreateDirectory(blockedPath);
        var manifest = store.CloneManifest();
        manifest.PendingDeletes[sha256] =
            new ArtworkSyncPendingDelete
            {
                Sha256 = sha256,
                ContentType = "image/png",
                RemoveNotBefore = Now.AddMinutes(-1),
            };
        using var lease = AcquireLease(store);

        await store.CollectGarbageAsync(
            lease,
            manifest,
            CancellationToken.None);

        Assert.True(manifest.PendingDeletes.ContainsKey(sha256));
        Assert.True(Directory.Exists(blockedPath));
    }

    [Fact]
    public async Task CollectGarbage_drops_expired_delete_for_live_item()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            time);
        var sha256 = new string('a', 64);
        var path = Path.Combine(
            store.ObjectDirectory,
            $"{sha256}.img");
        await File.WriteAllBytesAsync(path, Png());
        var manifest = store.CloneManifest();
        manifest.Items["song-a"] = Item("song-a", sha256);
        manifest.PendingDeletes[sha256] =
            new ArtworkSyncPendingDelete
            {
                Sha256 = sha256,
                ContentType = "image/png",
                RemoveNotBefore = Now.AddMinutes(-1),
            };
        using var lease = AcquireLease(store);

        await store.CollectGarbageAsync(
            lease,
            manifest,
            CancellationToken.None);

        Assert.Empty(manifest.PendingDeletes);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task CollectGarbage_deletes_old_unreferenced_entries()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions
            {
                OrphanGrace = TimeSpan.FromHours(1),
            },
            time);
        var referencedSha = new string('a', 64);
        var orphanSha = new string('b', 64);
        var referencedPath = Path.Combine(
            store.ObjectDirectory,
            $"{referencedSha}.img");
        var orphanPath = Path.Combine(
            store.ObjectDirectory,
            $"{orphanSha}.img");
        var strayPath = Path.Combine(
            store.ObjectDirectory,
            "stray.txt");
        var directoryPath = Path.Combine(
            store.ObjectDirectory,
            "stray-directory");
        await File.WriteAllBytesAsync(referencedPath, Png());
        await File.WriteAllBytesAsync(orphanPath, Png());
        await File.WriteAllTextAsync(strayPath, "stray");
        Directory.CreateDirectory(directoryPath);
        var old = Now.AddHours(-2).UtcDateTime;
        foreach (var path in new[]
                 {
                     referencedPath,
                     orphanPath,
                     strayPath,
                     directoryPath,
                 })
        {
            SetLastWriteTimeUtc(path, old);
        }

        var manifest = store.CloneManifest();
        manifest.Items["song-a"] =
            Item("song-a", referencedSha);
        using var lease = AcquireLease(store);

        await store.CollectGarbageAsync(
            lease,
            manifest,
            CancellationToken.None);

        Assert.True(File.Exists(referencedPath));
        Assert.False(File.Exists(orphanPath));
        Assert.False(File.Exists(strayPath));
        Assert.False(Directory.Exists(directoryPath));
    }

    [Theory]
    [InlineData("{")]
    [InlineData(
        """{"formatVersion":2,"epoch":"future","revision":4}""")]
    public void LoadManifestForWriter_quarantines_corrupt_or_future_manifest(
        string contents)
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            new FakeTimeProvider(Now));
        File.WriteAllText(store.ManifestPath, contents);
        using var lease = AcquireLease(store);

        var loaded =
            store.LoadManifestForWriter(lease);

        Assert.Equal(
            ArtworkSyncStore.FormatVersion,
            loaded.FormatVersion);
        Assert.False(string.IsNullOrWhiteSpace(loaded.Epoch));
        Assert.Equal(
            contents,
            File.ReadAllText(
                Path.Combine(
                    store.RootDirectory,
                    "manifest.corrupt.json")));
        Assert.Equal(loaded.Epoch, store.GetSnapshot().Epoch);
    }

    [Fact]
    public void LoadManifestForWriter_reloads_disk_without_restat()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            new FakeTimeProvider(Now));
        var originalEpoch = store.GetSnapshot().Epoch;
        var replacement = new ArtworkSyncManifest
        {
            FormatVersion = ArtworkSyncStore.FormatVersion,
            Epoch = Guid.NewGuid().ToString("N"),
            Revision = 7,
        };
        File.WriteAllText(
            store.ManifestPath,
            JsonSerializer.Serialize(replacement));
        using var lease = AcquireLease(store);

        var loaded =
            store.LoadManifestForWriter(lease);

        Assert.Equal(replacement.Epoch, loaded.Epoch);
        Assert.Equal(7, loaded.Revision);
        Assert.NotEqual(originalEpoch, loaded.Epoch);
        Assert.Equal(
            loaded.Epoch,
            store.GetSnapshot().Epoch);
    }

    [Fact]
    public void LoadManifestForWriter_aborts_on_manifest_io_failure()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            new FakeTimeProvider(Now));
        using var lease = AcquireLease(store);
        var manifest = store.CloneManifest();
        store.CommitManifest(lease, manifest);
        var epoch = store.GetSnapshot().Epoch;
        using var unavailable = new FileStream(
            store.ManifestPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.None);

        Assert.Throws<ArtworkManifestUnavailableException>(
            () => store.LoadManifestForWriter(lease));
        Assert.Equal(epoch, store.GetSnapshot().Epoch);
        Assert.False(
            File.Exists(
                Path.Combine(
                    store.RootDirectory,
                    "manifest.corrupt.json")));
    }

    [Fact]
    public async Task WriteObjectAsync_repairs_truncated_and_wrong_hash_objects()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            new FakeTimeProvider(Now));
        var bytes = Png();
        var sha256 = Convert.ToHexStringLower(
            SHA256.HashData(bytes));
        var destination = Path.Combine(
            store.ObjectDirectory,
            $"{sha256}.img");
        await File.WriteAllBytesAsync(
            destination,
            bytes[..4]);
        using var lease = AcquireLease(store);

        await store.WriteObjectAsync(
            lease,
            sha256,
            bytes,
            CancellationToken.None);

        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(destination));

        var wrongHashBytes = (byte[])bytes.Clone();
        wrongHashBytes[^1] ^= 1;
        await File.WriteAllBytesAsync(
            destination,
            wrongHashBytes);
        await store.WriteObjectAsync(
            lease,
            sha256,
            bytes,
            CancellationToken.None);

        Assert.Equal(
            bytes,
            await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public void Reader_refresh_retries_after_transient_manifest_failure()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(
            new ArtworkSyncOptions(),
            time);
        using var lease = AcquireLease(store);
        var original = store.CloneManifest();
        store.CommitManifest(lease, original);
        var replacement = new ArtworkSyncManifest
        {
            FormatVersion = ArtworkSyncStore.FormatVersion,
            Epoch = Guid.NewGuid().ToString("N"),
            Revision = 9,
        };
        File.WriteAllText(
            store.ManifestPath,
            JsonSerializer.Serialize(replacement));
        using (var unavailable = new FileStream(
                   store.ManifestPath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.None))
        {
            time.Advance(TimeSpan.FromSeconds(6));
            Assert.Equal(
                original.Epoch,
                store.GetSnapshot().Epoch);
        }

        time.Advance(TimeSpan.FromSeconds(6));

        Assert.Equal(
            replacement.Epoch,
            store.GetSnapshot().Epoch);
    }

    [Fact]
    public void Mutations_require_an_active_lease_from_the_same_store()
    {
        using var firstTemp = new TemporaryDirectory();
        using var secondTemp = new TemporaryDirectory();
        var first = firstTemp.CreateStore();
        var second = secondTemp.CreateStore();
        var lease = AcquireLease(first);

        Assert.False(first.TryAcquireWriterLock(out _));
        Assert.Throws<InvalidOperationException>(
            () => second.CommitManifest(lease, second.CloneManifest()));
        lease.Dispose();
        Assert.Throws<InvalidOperationException>(
            () => first.SweepTemporaryDirectory(lease));
        Assert.True(first.TryAcquireWriterLock(out var replacement));
        replacement.Dispose();
    }

    [Fact]
    public async Task ResolveObject_requires_a_file_and_live_or_unexpired_reference()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(time: time);
        var sha = new string('a', 64);
        var manifest = store.CloneManifest();
        manifest.PendingDeletes[sha] = new ArtworkSyncPendingDelete
        {
            Sha256 = sha,
            ContentType = "image/png",
            RemoveNotBefore = Now.AddMinutes(1),
        };
        using var lease = AcquireLease(store);
        store.CommitManifest(lease, manifest);
        Assert.False(store.TryResolveObject(sha, out _));
        await File.WriteAllBytesAsync(Path.Combine(store.ObjectDirectory, $"{sha}.img"), Png());
        Assert.True(store.TryResolveObject(sha, out var pending));
        Assert.Equal("image/png", pending!.ContentType);

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.False(store.TryResolveObject(sha, out _));
        manifest.Items["song-a"] = Item("song-a", sha);
        manifest.Revision++;
        store.CommitManifest(lease, manifest);
        Assert.True(store.TryResolveObject(sha, out var live));
        Assert.Equal(sha, live!.Sha256);
    }

    [Fact]
    public void Reader_keeps_last_snapshot_when_replacement_is_corrupt_or_removed()
    {
        using var temp = new TemporaryDirectory();
        var time = new FakeTimeProvider(Now);
        var store = temp.CreateStore(time: time);
        using var lease = AcquireLease(store);
        var manifest = store.CloneManifest();
        manifest.Revision = 3;
        store.CommitManifest(lease, manifest);
        File.WriteAllText(store.ManifestPath, "{invalid");
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(3, store.GetSnapshot().Revision);
        File.Delete(store.ManifestPath);
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(3, store.GetSnapshot().Revision);
    }

    [Fact]
    public void Failed_manifest_commit_does_not_publish_or_leave_staging_file()
    {
        using var temp = new TemporaryDirectory();
        var store = temp.CreateStore();
        using var lease = AcquireLease(store);
        var manifest = store.CloneManifest();
        manifest.Revision++;
        Directory.CreateDirectory(store.ManifestPath);

        Assert.ThrowsAny<IOException>(() => store.CommitManifest(lease, manifest));
        Assert.Equal(0, store.GetSnapshot().Revision);
        Assert.Empty(Directory.EnumerateFileSystemEntries(store.TemporaryDirectory));
    }

    [Fact]
    public void Constructor_does_not_throw_for_read_only_storage()
    {
        if (!OperatingSystem.IsLinux()
            && !OperatingSystem.IsMacOS())
        {
            return;
        }

        using var temp = new TemporaryDirectory();
        var readOnlyRoot = Path.Combine(
            temp.Path,
            "read-only");
        Directory.CreateDirectory(readOnlyRoot);
        File.SetUnixFileMode(
            readOnlyRoot,
            UnixFileMode.UserRead
            | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead
            | UnixFileMode.OtherExecute);
        try
        {
            var exception =
                Record.Exception(
                    () => new ArtworkSyncStore(
                        readOnlyRoot,
                        new ArtworkSyncOptions(),
                        NullLogger<ArtworkSyncStore>.Instance,
                        new FakeTimeProvider(Now)));

            Assert.Null(exception);
        }
        finally
        {
            File.SetUnixFileMode(
                readOnlyRoot,
                UnixFileMode.UserRead
                | UnixFileMode.UserWrite
                | UnixFileMode.UserExecute);
        }
    }

    private static ArtworkSyncWriterLease AcquireLease(
        ArtworkSyncStore store,
        bool? enforced = null)
    {
        if (!store.TryAcquireWriterLock(out var lease))
        {
            throw new Xunit.Sdk.XunitException(
                "Could not acquire artwork writer lease.");
        }

        if (!enforced.HasValue
            || lease.Enforced == enforced.Value)
        {
            return lease;
        }

        lease.Dispose();
        return new ArtworkSyncWriterLease(
            store,
            enforced.Value,
            new FileStream(
                store.WriterLockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.Asynchronous));
    }

    private static ArtworkSyncItem Item(
        string songId,
        string sha256) =>
        new()
        {
            SongId = songId,
            Raw = $"{songId}.png",
            SourceUrl =
                $"https://cdn2.unrealengine.com/{songId}.png",
            Sha256 = sha256,
            Bytes = Png().Length,
            ContentType = "image/png",
            SourceLastModified = Now,
            VerifiedAt = Now,
        };

    private static byte[] Png() =>
        [
            0x89, 0x50, 0x4E, 0x47,
            0x0D, 0x0A, 0x1A, 0x0A,
            1,
        ];

    private static void SetLastWriteTimeUtc(
        string path,
        DateTime timestamp)
    {
        if (Directory.Exists(path))
        {
            Directory.SetLastWriteTimeUtc(path, timestamp);
        }
        else
        {
            File.SetLastWriteTimeUtc(path, timestamp);
        }
    }
}
