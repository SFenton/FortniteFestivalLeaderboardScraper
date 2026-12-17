using System.Text;
using System.Text.Json;

namespace FSTService.Sync;

/// <summary>
/// An opaque, versioned cursor containing independent domain positions.
/// Invalid cursor input is represented as an empty cursor and causes resets.
/// </summary>
public sealed class SyncCursor
{
    private const string Prefix = "s1.";
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly IReadOnlyDictionary<string, string> _positions;

    private SyncCursor(
        IReadOnlyDictionary<string, string> positions)
    {
        _positions = positions;
    }

    /// <summary>Parses cursor input without treating malformed data as an error.</summary>
    /// <param name="value">The optional client cursor.</param>
    /// <returns>A parsed or empty cursor.</returns>
    public static SyncCursor Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)
            || !value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return Empty;
        }

        try
        {
            var encoded = value.AsSpan(Prefix.Length);
            if (encoded.Length == 0)
                return Empty;

            var padding = (4 - encoded.Length % 4) % 4;
            var buffer = new char[encoded.Length + padding];
            for (var index = 0; index < encoded.Length; index++)
            {
                buffer[index] = encoded[index] switch
                {
                    '-' => '+',
                    '_' => '/',
                    _ => encoded[index],
                };
            }

            buffer.AsSpan(encoded.Length).Fill('=');
            var bytes = Convert.FromBase64CharArray(
                buffer,
                0,
                buffer.Length);
            using var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind
                != JsonValueKind.Object)
            {
                return Empty;
            }

            var positions =
                new Dictionary<string, string>(
                    StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind
                    == JsonValueKind.String)
                {
                    positions[property.Name] =
                        property.Value.GetString()!;
                }
            }

            return new SyncCursor(positions);
        }
        catch (Exception exception)
            when (exception is FormatException
                or JsonException
                or DecoderFallbackException)
        {
            return Empty;
        }
    }

    /// <summary>An empty cursor that resets every domain.</summary>
    public static SyncCursor Empty { get; } =
        new(new Dictionary<string, string>(
            StringComparer.Ordinal));

    /// <summary>
    /// Gets a revision only when it belongs to the expected snapshot epoch.
    /// </summary>
    public bool TryGetRevision(
        string domain,
        string epoch,
        out long revision)
    {
        revision = -1;
        if (!_positions.TryGetValue(domain, out var position))
            return false;

        var separator = position.IndexOf('.');
        if (separator <= 0
            || separator != position.LastIndexOf('.')
            || !string.Equals(
                position[..separator],
                epoch,
                StringComparison.Ordinal)
            || !long.TryParse(
                position[(separator + 1)..],
                out revision)
            || revision < 0)
        {
            revision = -1;
            return false;
        }

        return true;
    }

    /// <summary>Returns a stable canonical representation for ETag hashing.</summary>
    public string Normalize(IEnumerable<string> knownDomains)
    {
        var positions = knownDomains
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Where(_positions.ContainsKey)
            .ToDictionary(
                domain => domain,
                domain => _positions[domain],
                StringComparer.Ordinal);
        return positions.Count == 0
            ? string.Empty
            : Encode(positions);
    }

    /// <summary>Gets an exact opaque position for cursor-preserving merges.</summary>
    public bool TryGetPosition(string domain, out string position)
    {
        position = string.Empty;
        return _positions.TryGetValue(domain, out position!);
    }

    /// <summary>Builds a cursor containing the current position of each domain.</summary>
    public static string Create(
        IEnumerable<KeyValuePair<string, string>> positions)
    {
        var ordered = positions
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.Ordinal);
        return Encode(ordered);
    }

    private static string Encode(
        IReadOnlyDictionary<string, string> positions)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            positions,
            JsonOptions);
        return Prefix
               + Convert.ToBase64String(bytes)
                   .TrimEnd('=')
                   .Replace('+', '-')
                   .Replace('/', '_');
    }
}
