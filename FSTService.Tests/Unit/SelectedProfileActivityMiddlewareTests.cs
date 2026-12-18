using FSTService.Api;
using FSTService.Persistence;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace FSTService.Tests.Unit;

public sealed class SelectedProfileActivityMiddlewareTests
{
    [Theory]
    [InlineData("/api/sync")]
    [InlineData("/api/sync/subjects")]
    [InlineData("/api/sync/offline/v1/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("/api/sync/ws?v=2")]
    public async Task All_three_valid_selected_header_shapes_never_write_on_sync(string path)
    {
        var meta=Substitute.For<IMetaDatabase>();
        foreach(var shape in Enumerable.Range(0,3))
        {
            var context=new DefaultHttpContext(); context.Request.Path=path.Split('?')[0];
            switch(shape)
            {
                case 0: context.Request.Headers["X-FST-Selected-Profile-Type"]="player"; context.Request.Headers["X-FST-Selected-Profile-Id"]="account"; break;
                case 1: context.Request.Headers["X-FST-Selected-Player"]="account"; break;
                case 2: context.Request.Headers["X-FST-Selected-Profile-Type"]="band"; context.Request.Headers["X-FST-Selected-Band-Id"]="band"; context.Request.Headers["X-FST-Selected-Band-Type"]="Band_Duets"; context.Request.Headers["X-FST-Selected-Band-Team-Key"]="a:b"; break;
            }
            Assert.True(SelectedProfileHeaders.TryParse(context.Request.Headers,out _));
            await SelectedProfileActivityMiddleware.RecordActivityIfNeededAsync(context,meta,null,false);
            meta.DidNotReceive().TouchWebRegistrationActivity(Arg.Any<string>());
            meta.DidNotReceive().RegisterSelectedBandActivity(Arg.Any<string>(),Arg.Any<string>(),Arg.Any<string>());
        }
    }
}
