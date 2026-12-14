namespace FSTService.Api;

/// <summary>Normalizes public catalogue artwork URLs without changing their payload.</summary>
internal static class AlbumArtUrl
{
    internal const string SourcePrefix = "https://cdn2.unrealengine.com/";

    /// <summary>
    /// Removes the known Epic CDN prefix from an artwork URL.
    /// </summary>
    /// <param name="url">The provider artwork URL.</param>
    /// <returns>The path relative to the CDN, or the original value.</returns>
    internal static string? Trim(string? url) =>
        url is not null
        && url.StartsWith(
            SourcePrefix,
            StringComparison.Ordinal)
            ? url[SourcePrefix.Length..]
            : url;
}
