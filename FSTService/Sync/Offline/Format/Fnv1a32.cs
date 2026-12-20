using System.Text;

namespace FSTService.Sync.Offline.Format;

/// <summary>Exact-case FNV-1a 32-bit shard bucketing.</summary>
public static class Fnv1a32
{
    public static uint Hash(string value)
    {
        var hash = 0x811c9dc5u;
        foreach (var b in Encoding.UTF8.GetBytes(value))
            hash = unchecked((hash ^ b) * 0x01000193u);
        return hash;
    }

    public static int Bucket(string songId) => (int)(Hash(songId) % OfflineSyncLimits.BoardBuckets);
}
