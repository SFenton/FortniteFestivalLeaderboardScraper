using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using FortniteFestival.Core;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;

namespace FSTService.Tests.Unit;

public sealed class SongWireProjectionParityTests
{
    [Fact]
    public void Projection_preserves_public_songs_bytes_and_item_hash()
    {
        var options = new JsonSerializerOptions(
            JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition =
                JsonIgnoreCondition.WhenWritingNull,
        };
        var song = new Song
        {
            track = new Track
            {
                su = "song-a",
                tt = "Title",
                an = "Artist",
                ab = "Album",
                ry = 2026,
                mt = 140,
                sig = "4/4",
                dn = 180,
                au = $"{ApiEndpoints.AlbumArtPrefix}cover.png",
                ge = ["Rock"],
                @in = null,
            },
        };
        var expectedItem =
            "{\"songId\":\"song-a\",\"title\":\"Title\",\"artist\":\"Artist\",\"album\":\"Album\",\"year\":2026,\"tempo\":140,\"sig\":\"4/4\",\"durationSeconds\":180,\"albumArt\":\"cover.png\",\"genres\":[\"Rock\"]}"u8
                .ToArray();
        var expected = SongWireProjection.BuildSongsJson(
            new SongsWireSnapshot(
                12,
                44,
                "9",
                [
                    new SongWireItem(
                        "song-a",
                        expectedItem,
                        Convert.ToHexStringLower(
                            SHA256.HashData(expectedItem))),
                ]),
            options);
        var projected = SongWireProjection.Project(
            [song],
            new Dictionary<string, SongMaxScores>(),
            12,
            popTiers: null,
            options,
            publicationId: 44,
            contentRevision: 9);
        var actual = SongsCacheService.BuildSongsJson(
            [song],
            new Dictionary<string, SongMaxScores>(),
            12,
            popTiers: null,
            options);

        Assert.Equal(expected, actual);
        Assert.Equal(
            expectedItem,
            projected.Items[0].Utf8Json.ToArray());
        Assert.Equal(
            Convert.ToHexStringLower(
                SHA256.HashData(expectedItem)),
            projected.Items[0].Sha256);
        Assert.Equal(44, projected.PublicationId);
        Assert.Equal("9", projected.ContentRevision);
    }
}
