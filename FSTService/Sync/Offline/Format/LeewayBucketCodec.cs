using FSTService.Scraping;

namespace FSTService.Sync.Offline.Format;

/// <summary>Encodes 101 leeway deltas and exact flags without a state machine.</summary>
public static class LeewayBucketCodec
{
    public static string? Removed(LeaderboardRankOffsetData? data) =>
        data is null ? null : Removed(data.Removed);

    public static string Removed(int[] removed)
    {
        if (removed.Length != OfflineSyncLimits.LeewayBuckets) throw new ArgumentException("Expected 101 leeway buckets.", nameof(removed));
        using var buffer = new MemoryStream();
        var previous = 0L;
        foreach (var value in removed)
        {
            var delta = value - previous;
            previous = value;
            var zigzag = (ulong)(delta < 0 ? -delta * 2 - 1 : delta * 2);
            while (zigzag >= 128) { buffer.WriteByte((byte)((zigzag & 127) | 128)); zigzag >>= 7; }
            buffer.WriteByte((byte)zigzag);
        }
        return Convert.ToBase64String(buffer.ToArray());
    }

    public static string? Exact(LeaderboardRankOffsetData? data) =>
        data is null ? null : Exact(data.Exact);

    public static string Exact(bool[] exact)
    {
        if (exact.Length != OfflineSyncLimits.LeewayBuckets) throw new ArgumentException("Expected 101 leeway buckets.", nameof(exact));
        var bytes = new byte[OfflineSyncLimits.LeewayBitsetBytes];
        for (var i = 0; i < exact.Length; i++)
            if (exact[i]) bytes[i / 8] |= (byte)(1 << (i % 8));
        return Convert.ToBase64String(bytes);
    }
}
