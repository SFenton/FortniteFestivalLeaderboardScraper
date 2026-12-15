using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using FortniteFestival.Core;
using FSTService.Persistence;
using FSTService.Scraping;

namespace FSTService.Api;

/// <summary>One lossless public song projection and its content hash.</summary>
public sealed record SongWireItem(
    string SongId,
    ReadOnlyMemory<byte> Utf8Json,
    string Sha256);

/// <summary>The publication and per-song state used by songs synchronization.</summary>
public sealed record SongsWireSnapshot(
    int? CurrentSeason,
    long? PublicationId,
    string ContentRevision,
    IReadOnlyList<SongWireItem> Items);

/// <summary>Projects the exact per-song JSON used by the public songs route.</summary>
internal static class SongWireProjection
{
    internal static SongsWireSnapshot Project(
        IReadOnlyCollection<Song> sourceSongs,
        IReadOnlyDictionary<string, SongMaxScores> maxScoresMap,
        int currentSeason,
        IReadOnlyDictionary<
            (string SongId, string Instrument),
            PopulationTierData>? popTiers,
        JsonSerializerOptions jsonOptions,
        long? publicationId,
        long contentRevision)
    {
        var items = SongsCacheService.OrderSongsForPublicResponse(sourceSongs)
            .Select(song => ProjectItem(
                song,
                maxScoresMap,
                popTiers,
                jsonOptions))
            .ToArray();
        return new SongsWireSnapshot(
            currentSeason,
            publicationId,
            contentRevision.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            items);
    }

    internal static byte[] BuildSongsJson(
        SongsWireSnapshot snapshot,
        JsonSerializerOptions jsonOptions)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(
                   buffer,
                   new JsonWriterOptions
                   {
                       Encoder = jsonOptions.Encoder,
                       Indented = jsonOptions.WriteIndented,
                   }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("count", snapshot.Items.Count);
            writer.WriteNumber(
                "currentSeason",
                snapshot.CurrentSeason ?? 0);
            writer.WritePropertyName("songs");
            writer.WriteStartArray();
            foreach (var item in snapshot.Items)
            {
                writer.WriteRawValue(item.Utf8Json.Span);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.WrittenMemory.ToArray();
    }

    private static SongWireItem ProjectItem(
        Song song,
        IReadOnlyDictionary<string, SongMaxScores> maxScoresMap,
        IReadOnlyDictionary<
            (string SongId, string Instrument),
            PopulationTierData>? popTiers,
        JsonSerializerOptions jsonOptions)
    {
        var songId = song.track!.su!;
        maxScoresMap.TryGetValue(songId, out var maxScores);

        Dictionary<string, PopulationTierData>? songPopTiers = null;
        if (popTiers is not null)
        {
            songPopTiers = new Dictionary<string, PopulationTierData>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var instrument in
                     GlobalLeaderboardScraper.AllInstruments)
            {
                if (popTiers.TryGetValue(
                        (songId, instrument),
                        out var populationTier))
                {
                    songPopTiers[instrument] = populationTier;
                }
            }

            if (songPopTiers.Count == 0)
                songPopTiers = null;
        }

        var payload = new
        {
            songId,
            title = song.track.tt,
            artist = song.track.an,
            album = song.track.ab,
            year = song.track.ry,
            tempo = song.track.mt,
            sig = song.track.sig,
            durationSeconds =
                song.track.dn == 0 ? (int?)null : song.track.dn,
            albumArt = AlbumArtUrl.Trim(song.track.au),
            genres = song.track.ge,
            doubleBassSupported = maxScores?.DoubleBassSupported,
            difficulty = song.track.@in is null
                ? null
                : new
                {
                    guitar = (int?)song.track.@in.gr,
                    bass = (int?)song.track.@in.ba,
                    vocals = (int?)song.track.@in.vl,
                    drums = (int?)song.track.@in.ds,
                    proGuitar = (int?)song.track.@in.pg,
                    proBass = (int?)song.track.@in.pb,
                    proDrums = (int?)song.track.@in.pd,
                    proCymbals = (int?)song.track.@in.pd,
                    proVocals =
                        Track.HasChartedDifficulty(song.track.@in.bd)
                            ? song.track.@in.bd
                            : (int?)null,
                },
            maxScores =
                SongsCacheService.BuildPublicMaxScores(maxScores),
            populationTiers = songPopTiers,
            pathsGeneratedAt = maxScores?.GeneratedAt,
            pathArtifactGenerationId =
                maxScores?.ArtifactGenerationId,
            pathExpectedInstruments = maxScores?.ExpectedInstruments,
            pathChoptVersion = maxScores?.CHOptVersion,
            pathChoptBinarySha256 =
                maxScores?.CHOptBinarySha256,
            pathGenerationProfile = maxScores?.GenerationProfile,
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(
            payload,
            jsonOptions);
        return new SongWireItem(
            songId,
            json,
            Convert.ToHexStringLower(SHA256.HashData(json)));
    }
}
