using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FSTService.Sync.Offline.Format;

/// <summary>Writes canonical fstc/1 UTF-8 and deterministic gzip wire bytes.</summary>
public static class OfflineShardWriter
{
    public static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static byte[] Gzip(ReadOnlyMemory<byte> raw)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(raw.Span);
        var result = output.ToArray();
        result[4] = result[5] = result[6] = result[7] = 0;
        result[9] = 0xFF;
        return result;
    }

    public static (byte[] Raw, byte[] Wire, string ColsSha256) Write(
        string domain, string shard, long publicationId, int dirEpoch, Action<Utf8JsonWriter> columns)
    {
        using var cols = new MemoryStream();
        using (var writer = new Utf8JsonWriter(cols, WriterOptions)) { columns(writer); writer.Flush(); }
        var colsBytes = cols.ToArray();
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, WriterOptions))
        {
            writer.WriteStartObject(); writer.WriteString("fmt", "fstc/1");
            writer.WriteString("domain", domain); writer.WriteString("shard", shard);
            writer.WriteNumber("pub", publicationId); writer.WriteNumber("dirEpoch", dirEpoch);
            writer.WritePropertyName("cols"); writer.WriteRawValue(colsBytes, skipInputValidation: true);
            writer.WriteEndObject(); writer.Flush();
        }
        var raw = output.ToArray();
        return (raw, Gzip(raw), Hash(colsBytes));
    }

    public static void Number(Utf8JsonWriter w, string name, double? value)
    {
        if (value is null) { w.WriteNull(name); return; }
        if (!double.IsFinite(value.Value)) throw new ArgumentException($"Non-finite value for {name}.", nameof(value));
        w.WriteNumber(name, value.Value);
    }
}
