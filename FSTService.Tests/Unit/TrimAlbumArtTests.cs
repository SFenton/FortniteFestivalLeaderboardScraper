using System.Text;
using FSTService.Api;

namespace FSTService.Tests.Unit;

public sealed class TrimAlbumArtTests
{
    public static TheoryData<string?, string?> Cases => new()
    {
        {
            "https://cdn2.unrealengine.com/frqpdul9ixmsfkth-512x512.jpg",
            "frqpdul9ixmsfkth-512x512.jpg"
        },
        {
            "https://cdn2.unrealengine.com/path/art.webp?x=1",
            "path/art.webp?x=1"
        },
        {
            "https://example.test/art.jpg",
            "https://example.test/art.jpg"
        },
        { "/already/relative.jpg", "/already/relative.jpg" },
        { null, null },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Shared_helper_preserves_legacy_song_and_shop_bytes(
        string? input,
        string? expected)
    {
        var legacySong = LegacyTrim(input);
        var legacyShop = LegacyTrim(input);
        var shared = AlbumArtUrl.Trim(input);

        Assert.Equal(expected, shared);
        Assert.Equal(
            Encoding.UTF8.GetBytes(legacySong ?? string.Empty),
            Encoding.UTF8.GetBytes(shared ?? string.Empty));
        Assert.Equal(
            Encoding.UTF8.GetBytes(legacyShop ?? string.Empty),
            Encoding.UTF8.GetBytes(shared ?? string.Empty));
    }

    private static string? LegacyTrim(string? url) =>
        url is not null
        && url.StartsWith(
            "https://cdn2.unrealengine.com/",
            StringComparison.Ordinal)
            ? url["https://cdn2.unrealengine.com/".Length..]
            : url;
}
