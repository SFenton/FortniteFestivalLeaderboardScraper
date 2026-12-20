using FSTService.Api;
using FSTService.Sync.Offline;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;

namespace FSTService.Tests.Unit;

public sealed class OfflineShardBlobEndpointTests
{
    [Fact]
    public async Task Blob_headers_range_and_conditional_dispose()
    {
        using var temp=new TemporaryDirectory();
        var store=new FileOfflineShardBlobStore(temp.Path,"Host=localhost",NullLogger<FileOfflineShardBlobStore>.Instance,OfflineShardBlobStoreMode.Writer);
        var blob=await store.WriteRawFstcAsync(System.Text.Encoding.UTF8.GetBytes("{}"),CancellationToken.None);
        var context=new DefaultHttpContext(); context.Request.Headers.AcceptEncoding="gzip"; context.Request.Headers.Range="bytes=0-1";
        var result=SyncEndpoints.BuildOfflineShardResult(context,blob.Sha256,store);
        Assert.IsType<FileStreamHttpResult>(result);
        Assert.Equal(blob.WireBytes,context.Response.ContentLength); Assert.Equal("none",context.Response.Headers.AcceptRanges);
        Assert.Equal("application/vnd.fst.offline+gzip",((FileStreamHttpResult)result).ContentType);
        Assert.False(context.Response.Headers.ContainsKey("Content-Encoding"));
        var conditional=new DefaultHttpContext(); conditional.Request.Headers.IfNoneMatch=$"\"{blob.Sha256}\"";
        Assert.Equal(304,Assert.IsType<StatusCodeHttpResult>(SyncEndpoints.BuildOfflineShardResult(conditional,blob.Sha256,store)).StatusCode);
        Assert.Equal("none",conditional.Response.Headers.AcceptRanges);
        var invalid=new DefaultHttpContext(); Assert.Equal(400,Assert.IsAssignableFrom<IStatusCodeHttpResult>(SyncEndpoints.BuildOfflineShardResult(invalid,"BAD",store)).StatusCode);
    }
}
