using System.Numerics;
using System.Text;
using System.Text.Json;

namespace FSTService.Sync.Subjects;

/// <summary>Lossless player wire encoder; valid-score variants retain their exact wire JSON.</summary>
public static class PlayerScoresFstcEncoder
{
    public static readonly string[] Columns = ["songId", "instrument", "apiOrd", "score", "accuracy", "fl", "season", "rank",
        "totalEntries", "percentile", "endTime", "lastPlayedAt", "minLeeway", "validScores", "isValid", "validScore",
        "validAccuracy", "validIsFc", "validStars", "validRank", "validTotalEntries", "validLastPlayedAt"];

    public static (byte[] Json, int Rows) Encode(byte[] published, long publication, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.Parse(published);
        var root = doc.RootElement;
        if (!root.TryGetProperty("scores", out var scores) || scores.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Published player cache lacks a score array.");
        var rows = scores.EnumerateArray().ToArray();
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = options.Encoder }))
        {
            writer.WriteStartObject();
            writer.WriteString("fmt", "fstc/1"); writer.WriteString("domain", "offline-subjects"); writer.WriteString("shard", "p.scores");
            writer.WriteNumber("pub", publication); writer.WriteNull("dirEpoch");
            writer.WriteStartObject("doc");
            writer.WritePropertyName("accountId"); writer.WriteRawValue(Leaf(root, "accountId"), skipInputValidation: true);
            writer.WritePropertyName("displayName"); writer.WriteRawValue(Leaf(root, "displayName"), skipInputValidation: true);
            writer.WriteNumber("totalScores", rows.Length); writer.WriteEndObject();
            writer.WriteStartObject("cols");
            foreach (var column in Columns)
            {
                writer.WriteStartArray(column);
                for (var i = 0; i < rows.Length; i++) WriteColumn(writer, column, rows[i], i, options);
                writer.WriteEndArray();
            }
            writer.WriteEndObject(); writer.WriteEndObject();
        }
        return (stream.ToArray(), rows.Length);
    }

    private static void WriteColumn(Utf8JsonWriter writer, string column, JsonElement row, int ordinal, JsonSerializerOptions options)
    {
        switch (column)
        {
            case "songId": writer.WriteRawValue(Leaf(row, "si"), skipInputValidation: true); break;
            case "instrument": writer.WriteNumberValue(Instrument(Get(row, "ins").GetString()!)); break;
            case "apiOrd": writer.WriteNumberValue(ordinal); break;
            case "score": writer.WriteRawValue(Leaf(row, "sc"), skipInputValidation: true); break;
            case "accuracy": var acc = Int(row, "acc", -1); writer.WriteNumberValue(acc >= 0 ? acc * 1000 : -1); break;
            case "fl": writer.WriteNumberValue(Flags(row)); break;
            case "season": writer.WriteRawValue(Leaf(row, "sn"), skipInputValidation: true); break;
            case "rank": writer.WriteNumberValue(Int(row, "rk", 0)); break;
            case "totalEntries": writer.WriteNumberValue(Int(row, "te", 0)); break;
            case "percentile": var p = Get(row, "pct"); if (p.ValueKind == JsonValueKind.Null || p.ValueKind == JsonValueKind.Undefined || p.GetDouble() == -1) writer.WriteNullValue(); else writer.WriteNumberValue(p.GetDouble()); break;
            case "endTime": writer.WriteRawValue(Leaf(row, "et"), skipInputValidation: true); break;
            case "lastPlayedAt": writer.WriteRawValue(Leaf(row, "lp"), skipInputValidation: true); break;
            case "minLeeway": writer.WriteRawValue(Leaf(row, "ml"), skipInputValidation: true); break;
            case "validScores": var vs = Get(row, "vs"); if (vs.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) writer.WriteNullValue(); else writer.WriteStringValue(vs.GetRawText()); break;
            default: writer.WriteNullValue(); break;
        }
    }

    public static int Instrument(string value)
    {
        var mask = Convert.ToInt32(value, 16);
        if (mask <= 0 || BitOperations.PopCount((uint)mask) != 1 || BitOperations.TrailingZeroCount((uint)mask) > 8)
            throw new InvalidDataException($"Invalid player instrument bitmask: {value}");
        return BitOperations.TrailingZeroCount((uint)mask);
    }

    public static int Flags(JsonElement row)
    {
        var stars = Int(row, "st", -1); var difficulty = Int(row, "dif", -1);
        if (stars < -1 || stars > 6 || difficulty < -1 || difficulty > 3) throw new InvalidDataException("Invalid player score flags.");
        var fc = Get(row, "fc"); return (fc.ValueKind == JsonValueKind.True ? 1 : 0) | 2 |
            ((stars >= 0 ? stars : 7) << 2) | ((difficulty >= 0 ? difficulty + 1 : 0) << 5);
    }

    internal static JsonElement Get(JsonElement row, string key) => row.TryGetProperty(key, out var value) ? value : default;
    private static int Int(JsonElement row, string key, int fallback) { var v = Get(row, key); return v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback; }
    private static string Leaf(JsonElement row, string key) { var v = Get(row, key); return v.ValueKind is JsonValueKind.Undefined ? "null" : v.GetRawText(); }
}
