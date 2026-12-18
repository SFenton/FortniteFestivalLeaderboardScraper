using FSTService.Sync.Offline;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace FSTService.Tests.Unit;

public sealed class FileOfflineShardBlobStoreTests
{
    [Fact]
    public async Task Writer_is_atomic_idempotent_and_readonly_rejects_mutations()
    {
        using var temp=new TemporaryDirectory();
        var writer=new FileOfflineShardBlobStore(temp.Path,"Host=localhost",NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        var raw=System.Text.Encoding.UTF8.GetBytes("{\"fmt\":\"fstc/1\"}");
        var first=await writer.WriteRawFstcAsync(raw,CancellationToken.None);
        var path=Path.Combine(writer.Root,first.Sha256[..2],first.Sha256+".bin");
        File.SetLastWriteTimeUtc(path,DateTime.UtcNow.AddDays(-2));
        var before=File.GetLastWriteTimeUtc(path);
        var second=await writer.WriteRawFstcAsync(raw,CancellationToken.None);
        Assert.Equal(first,second); Assert.True(File.GetLastWriteTimeUtc(path)>before);
        Assert.True(writer.TryOpenRead(first.Sha256,out var stream,out var size)); stream?.Dispose(); Assert.Equal(first.WireBytes,size);
        var reader=new FileOfflineShardBlobStore(temp.Path,"Host=localhost",NullLogger<FileOfflineShardBlobStore>.Instance);
        Assert.Throws<InvalidOperationException>(()=>reader.TryDelete(first.Sha256));
        Assert.Throws<InvalidOperationException>(()=>reader.SweepStaleTempFiles(TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>reader.WriteRawFstcAsync(raw,CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>reader.AcquireSharedWriteLeaseAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Writer_atomically_repairs_corrupt_active_blob_with_matching_sha()
    {
        using var temp = new TemporaryDirectory();
        var writer = new FileOfflineShardBlobStore(temp.Path, "Host=localhost", NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        var raw = System.Text.Encoding.UTF8.GetBytes("{\"fmt\":\"fstc/1\",\"domain\":\"offline-meta\",\"shard\":\"meta\"}");
        var first = await writer.WriteRawFstcAsync(raw, CancellationToken.None);
        var path = Path.Combine(writer.Root, first.Sha256[..2], first.Sha256 + ".bin");

        // Corrupt the active blob in place with the same length so only SHA mismatch detects it.
        var corrupt = new byte[first.WireBytes];
        Array.Fill(corrupt, (byte)0x5A);
        await File.WriteAllBytesAsync(path, corrupt);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.False(writer.TryVerifyExists(first.Sha256));

        var repaired = await writer.WriteRawFstcAsync(raw, CancellationToken.None);
        Assert.Equal(first, repaired);
        Assert.True(writer.TryVerifyExists(first.Sha256));
        Assert.True(writer.TryOpenRead(first.Sha256, out var stream, out var size));
        stream?.Dispose();
        Assert.Equal(first.WireBytes, size);
    }
}
