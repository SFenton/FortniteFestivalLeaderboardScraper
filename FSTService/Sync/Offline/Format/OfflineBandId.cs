namespace FSTService.Sync.Offline.Format;

/// <summary>Canonical lowercase UUID and big-endian bytes.</summary>
public static class OfflineBandId
{
    public static string Canonical(string value) => Guid.Parse(value).ToString("D").ToLowerInvariant();
    public static byte[] ToBigEndianBytes(string value) => Guid.Parse(value).ToByteArray(bigEndian: true);
}
