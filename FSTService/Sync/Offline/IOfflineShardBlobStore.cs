using Npgsql;

namespace FSTService.Sync.Offline;

public enum OfflineShardBlobStoreMode { ReadOnly, Writer }
public sealed record OfflineBlobRef(string Sha256, int WireBytes, int RawBytes);
public sealed record OfflineBlobFile(string Sha256, string FullPath, DateTimeOffset LastWriteUtc, long Length);

/// <summary>Shared writer/read contract for global and subject shards.</summary>
public interface IOfflineShardBlobStore
{
    string Root { get; }
    Task<IAsyncDisposable> AcquireSharedWriteLeaseAsync(CancellationToken ct);
    Task<OfflineBlobRef> WriteWireAsync(ReadOnlyMemory<byte> gzippedWireBytes, int rawBytes, CancellationToken ct);
    Task<OfflineBlobRef> WriteRawFstcAsync(ReadOnlyMemory<byte> rawFstcJsonUtf8, CancellationToken ct);
    Task MarkReferencedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, IEnumerable<string> sha256s, CancellationToken ct);
    bool TryOpenRead(string sha256, out Stream? wireStream, out long wireBytes);
    bool TryVerifyExists(string sha256);
    IAsyncEnumerable<OfflineBlobFile> EnumerateAsync(CancellationToken ct);
    bool TryDelete(string sha256);
    int SweepStaleTempFiles(TimeSpan maxAge);
}
