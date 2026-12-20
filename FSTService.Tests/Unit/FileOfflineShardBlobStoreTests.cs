using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;
using FSTService.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Tests.Unit;

public sealed class FileOfflineShardBlobStoreTests
{
    [Fact]
    public async Task Writes_reject_out_of_range_raw_and_wire_sizes_before_touching_storage()
    {
        var writer = new FileOfflineShardBlobStore(".", "Host=localhost",
            NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);

        foreach (var raw in new[] { Array.Empty<byte>(), new byte[OfflineSyncLimits.MaxRawBytes + 1] })
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                writer.WriteRawFstcAsync(raw, CancellationToken.None));
            Assert.Equal("rawFstcJsonUtf8", error.ParamName);
        }
        foreach (var wire in new[] { Array.Empty<byte>(), new byte[OfflineSyncLimits.MaxWireBytes + 1] })
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                writer.WriteWireAsync(wire, 1, CancellationToken.None));
            Assert.Equal("gzippedWireBytes", error.ParamName);
        }
        foreach (var rawSize in new[] { 0, OfflineSyncLimits.MaxRawBytes + 1 })
        {
            var error = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                writer.WriteWireAsync(new byte[] { 1 }, rawSize, CancellationToken.None));
            Assert.Equal("rawBytes", error.ParamName);
        }
    }

    [Fact]
    public void Advisory_connections_retain_redacted_data_source_credentials_and_never_pool()
    {
        using var temp = new TemporaryDirectory();
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=unused;Pooling=true;Password=private-test-value");
        Assert.Null(new NpgsqlConnectionStringBuilder(source.ConnectionString).Password);
        var writer = new FileOfflineShardBlobStore(Options.Create(new ScraperOptions { DataDirectory = temp.Path }), source,
            NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        using var connection = writer.CreateLeaseConnection();
        var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        Assert.False(settings.Pooling);
        Assert.False(settings.Multiplexing);
        Assert.Equal("private-test-value", settings.Password);
        var fromFactory = new FileOfflineShardBlobStore(Options.Create(new ScraperOptions { DataDirectory = temp.Path }), source,
            NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer,
            new PostgresUnpooledConnectionFactory("Host=localhost;Database=unused;Password=private-test-value"));
        using var configured = fromFactory.CreateLeaseConnection();
        Assert.Equal("private-test-value", new NpgsqlConnectionStringBuilder(configured.ConnectionString).Password);
        var raw = new FileOfflineShardBlobStore(temp.Path, "Host=localhost;Database=unused;Password=private-test-value",
            NullLogger<FileOfflineShardBlobStore>.Instance, OfflineShardBlobStoreMode.Writer);
        using var rawConnection = raw.CreateLeaseConnection();
        Assert.Equal("private-test-value", new NpgsqlConnectionStringBuilder(rawConnection.ConnectionString).Password);
    }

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
