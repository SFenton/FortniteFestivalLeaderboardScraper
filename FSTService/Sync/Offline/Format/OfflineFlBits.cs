namespace FSTService.Sync.Offline.Format;

/// <summary>Unsigned wire flags, deliberately excluding rank source.</summary>
public static class OfflineFlBits
{
    public static int Encode(bool? isFc, int? stars, int? difficulty) =>
        (isFc == true ? 1 : 0) | (isFc.HasValue ? 2 : 0)
        | ((stars is >= 0 and <= 6 ? stars.Value : 7) << 2)
        | ((difficulty is >= 0 and <= 3 ? difficulty.Value + 1 : 0) << 5);
}
