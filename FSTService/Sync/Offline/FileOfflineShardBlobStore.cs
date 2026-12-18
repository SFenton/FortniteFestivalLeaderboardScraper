using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FSTService.Persistence;
using FSTService.Sync.Offline.Format;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Sync.Offline;

/// <summary>Content-addressed filesystem store with PostgreSQL GC write leases.</summary>
public sealed class FileOfflineShardBlobStore : IOfflineShardBlobStore
{
    public const long OfflineBlobGcLockId = 7311506720944717314L;
    private static readonly Regex ShaPattern = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly ConcurrentDictionary<string, (long Length, long Ticks)> _verified = new(StringComparer.Ordinal);
    private readonly OfflineShardBlobStoreMode _mode;
    private readonly Func<NpgsqlConnection> _connection;
    private readonly ILogger<FileOfflineShardBlobStore> _log;

    public FileOfflineShardBlobStore(IOptions<ScraperOptions> options, NpgsqlDataSource source,
        ILogger<FileOfflineShardBlobStore> log, OfflineShardBlobStoreMode mode = OfflineShardBlobStoreMode.ReadOnly,
        PostgresUnpooledConnectionFactory? unpooled = null)
        : this(options.Value.DataDirectory, () => OfflineAdvisoryConnections.Create(source, unpooled), log, mode) { }

    public FileOfflineShardBlobStore(string dataDirectory, string connection, ILogger<FileOfflineShardBlobStore> log,
        OfflineShardBlobStoreMode mode = OfflineShardBlobStoreMode.ReadOnly)
        : this(dataDirectory, () => OfflineAdvisoryConnections.FromConnectionString(connection), log, mode) { }

    private FileOfflineShardBlobStore(string dataDirectory, Func<NpgsqlConnection> connection, ILogger<FileOfflineShardBlobStore> log,
        OfflineShardBlobStoreMode mode)
    {
        Root = Path.Combine(Path.GetFullPath(dataDirectory), "sync", "offline", "v1");
        _connection = connection; _log = log; _mode = mode;
    }

    public string Root { get; }
    internal NpgsqlConnection CreateLeaseConnection() => _connection();
    public static bool IsValidSha(string? sha) => sha is not null && ShaPattern.IsMatch(sha);
    private string PathFor(string sha) => Path.Combine(Root, sha[..2], sha + ".bin");
    private void RequireWriter()
    {
        if (_mode != OfflineShardBlobStoreMode.Writer)
            throw new InvalidOperationException("Offline shard blob store is read-only.");
    }

    public async Task<IAsyncDisposable> AcquireSharedWriteLeaseAsync(CancellationToken ct)
    {
        RequireWriter();
        return await AcquireLeaseAsync(shared: true, ct);
    }

    internal async Task<IAsyncDisposable> AcquireExclusiveGcLeaseAsync(CancellationToken ct)
    {
        RequireWriter();
        return await AcquireLeaseAsync(shared: false, ct);
    }

    private async Task<IAsyncDisposable> AcquireLeaseAsync(bool shared, CancellationToken ct)
    {
        var connection = CreateLeaseConnection();
        try
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT pg_advisory_lock{(shared ? "_shared" : "")}({OfflineBlobGcLockId})";
            await command.ExecuteNonQueryAsync(ct);
            return new Lease(connection, shared);
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    public async Task<OfflineBlobRef> WriteRawFstcAsync(ReadOnlyMemory<byte> rawFstcJsonUtf8, CancellationToken ct)
    {
        RequireWriter();
        if (rawFstcJsonUtf8.Length is < 1 or > OfflineSyncLimits.MaxRawBytes)
            throw new ArgumentOutOfRangeException(nameof(rawFstcJsonUtf8));
        return await WriteWireAsync(OfflineShardWriter.Gzip(rawFstcJsonUtf8), rawFstcJsonUtf8.Length, ct);
    }

    public async Task<OfflineBlobRef> WriteWireAsync(ReadOnlyMemory<byte> gzippedWireBytes, int rawBytes, CancellationToken ct)
    {
        RequireWriter();
        if (gzippedWireBytes.Length is < 1 or > OfflineSyncLimits.MaxWireBytes)
            throw new ArgumentOutOfRangeException(nameof(gzippedWireBytes));
        if (rawBytes is < 1 or > OfflineSyncLimits.MaxRawBytes)
            throw new ArgumentOutOfRangeException(nameof(rawBytes));
        var sha = OfflineShardWriter.Hash(gzippedWireBytes.Span);
        var final = PathFor(sha);
        Directory.CreateDirectory(Path.GetDirectoryName(final)!);
        if (VerifyFile(final, sha, gzippedWireBytes.Length)) { Touch(final); return new(sha, gzippedWireBytes.Length, rawBytes); }
        var temp = Path.Combine(Path.GetDirectoryName(final)!, $".{sha}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough | FileOptions.Asynchronous))
            {
                await stream.WriteAsync(gzippedWireBytes, ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temp, final, overwrite: false); }
            catch (IOException) when (File.Exists(final))
            {
                if (VerifyFile(final, sha, gzippedWireBytes.Length)) Touch(final);
                else { _verified.TryRemove(sha, out _); File.Move(temp, final, overwrite: true); }
            }
            if (!VerifyFile(final, sha, gzippedWireBytes.Length))
                throw new IOException($"Offline shard SHA mismatch: {sha}.");
            SyncDirectory(Path.GetDirectoryName(final)!);
            Touch(final);
            return new(sha, gzippedWireBytes.Length, rawBytes);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task MarkReferencedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, IEnumerable<string> sha256s, CancellationToken ct)
    {
        RequireWriter();
        var shas = sha256s.Distinct(StringComparer.Ordinal).ToArray();
        if (shas.Length == 0) return;
        await using var cmd = new NpgsqlCommand("UPDATE sync_offline_blob SET unreferenced_since = NULL WHERE sha256 = ANY(@shas) AND unreferenced_since IS NOT NULL", conn, tx);
        cmd.Parameters.AddWithValue("shas", shas);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public bool TryOpenRead(string sha256, out Stream? wireStream, out long wireBytes)
    {
        wireStream = null; wireBytes = 0;
        if (!IsValidSha(sha256)) return false;
        try
        {
            var path = PathFor(sha256);
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            try
            {
                if (stream.Length is < 1 or > OfflineSyncLimits.MaxWireBytes || !VerifyStream(stream, sha256, File.GetLastWriteTimeUtc(path).Ticks))
                { stream.Dispose(); return false; }
                stream.Position = 0; wireStream = stream; wireBytes = stream.Length; return true;
            }
            catch { stream.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _log.LogDebug(ex, "Offline shard {Sha} unavailable.", sha256); return false; }
    }

    public bool TryVerifyExists(string sha256)
    {
        if (!IsValidSha(sha256)) return false;
        if (!TryOpenRead(sha256, out var stream, out _)) return false;
        stream?.Dispose();
        if (_mode == OfflineShardBlobStoreMode.Writer) Touch(PathFor(sha256));
        return true;
    }

    public async IAsyncEnumerable<OfflineBlobFile> EnumerateAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (!Directory.Exists(Root)) yield break;
        foreach (var file in Directory.EnumerateFiles(Root, "*.bin", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var sha = Path.GetFileNameWithoutExtension(file);
            if (!IsValidSha(sha) || Path.GetFileName(Path.GetDirectoryName(file)) != sha[..2]) continue;
            var info = new FileInfo(file);
            if (info.Exists) yield return new(sha, file, info.LastWriteTimeUtc, info.Length);
        }
        await Task.CompletedTask;
    }

    public bool TryDelete(string sha256)
    {
        RequireWriter();
        if (!IsValidSha(sha256)) return false;
        var path = PathFor(sha256);
        if (!File.Exists(path)) return false;
        File.Delete(path); _verified.TryRemove(sha256, out _); SyncDirectory(Path.GetDirectoryName(path)!); return true;
    }

    public int SweepStaleTempFiles(TimeSpan maxAge)
    {
        RequireWriter();
        if (!Directory.Exists(Root)) return 0;
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(Root, ".*.tmp", SearchOption.AllDirectories))
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow - maxAge)
            { File.Delete(path); count++; }
        return count;
    }

    private static bool VerifyFile(string path, string sha, long expectedLength)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length == expectedLength && Convert.ToHexStringLower(SHA256.HashData(stream)) == sha;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private bool VerifyStream(Stream stream, string sha, long ticks)
    {
        if (_verified.TryGetValue(sha, out var cached) && cached == (stream.Length, ticks)) return true;
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (actual != sha) { _verified.TryRemove(sha, out _); _log.LogError("Offline shard SHA mismatch: {Sha} (actual {Actual}).", sha, actual); return false; }
        if (_verified.Count >= 4096) _verified.Clear();
        _verified[sha] = (stream.Length, ticks);
        return true;
    }

    private static void Touch(string path) => File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

    [DllImport("libc", SetLastError = true)] private static extern int open(string pathname, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    private static void SyncDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) return;
        var fd = open(path, 0);
        if (fd < 0) throw new IOException($"Cannot open offline directory for fsync: {path}.");
        try { if (fsync(fd) != 0) throw new IOException($"Offline directory fsync failed: {path}."); }
        finally { close(fd); }
    }

    private sealed class Lease(NpgsqlConnection connection, bool shared) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT pg_advisory_unlock{(shared ? "_shared" : "")}({OfflineBlobGcLockId})";
                await command.ExecuteNonQueryAsync();
            }
            finally { await connection.DisposeAsync(); }
        }
    }
}
