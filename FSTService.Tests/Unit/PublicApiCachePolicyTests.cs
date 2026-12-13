using FSTService.Api;
using Microsoft.AspNetCore.Http;

namespace FSTService.Tests.Unit;

public sealed class PublicApiCachePolicyTests
{
    [Theory]
    [InlineData("/api/player/account-1/bands?teamKey=team-1")]
    [InlineData("/api/rankings/bands/Band_Duets/team-1/history?days=7")]
    [InlineData("/api/bands/band-1?teamKey=team-1")]
    [InlineData("/api/leaderboard/song-1/bands/Band_Duets?accountId=account-1")]
    public void KeylessExplicitOverlaysUseProfileInvariantCacheKeys(
        string requestTarget)
    {
        var key = BuildCacheKey(
            requestTarget,
            selectedProfileType: null);
        var profiledKey = BuildCacheKey(
            requestTarget,
            selectedProfileType: "band");

        Assert.Equal(key, profiledKey);
        Assert.Contains(
            requestTarget[
                requestTarget.IndexOf('?')..],
            key,
            StringComparison.Ordinal);
    }

    private static string BuildCacheKey(
        string requestTarget,
        string? selectedProfileType)
    {
        var queryIndex = requestTarget.IndexOf('?');
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = requestTarget[..queryIndex];
        context.Request.QueryString =
            new QueryString(requestTarget[queryIndex..]);
        if (selectedProfileType is not null)
        {
            context.Request.Headers[
                SelectedProfileHeaders
                    .SelectedProfileTypeHeader] =
                selectedProfileType;
            context.Request.Headers[
                SelectedProfileHeaders
                    .SelectedProfileIdHeader] =
                "selected-profile";
        }

        return PublicApiResponseCachePolicy
            .BuildCacheKey(context.Request);
    }
}
