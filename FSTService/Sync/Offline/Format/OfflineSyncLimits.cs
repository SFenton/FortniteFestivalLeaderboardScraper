namespace FSTService.Sync.Offline.Format;

/// <summary>Fixed offline wire and publication limits.</summary>
public static class OfflineSyncLimits
{
    public const int GlobalRankingsTopN = 200, TopN = GlobalRankingsTopN, SongBoardTopN = 10, SongBoardOverflowCap = 30, SongBandBoardTopN = 10;
    public const int MaxWireBytes = 4_194_304, MaxRawBytes = 16_777_216;
    public const int DirShardSize = 4096, BoardBuckets = 8, ProfilesAccountShards = 16, ProfilesBandShards = 4;
    public const int RetainedRevisions = 96, MaxBandCombosPerType = 64, LeewayMinTenths = -50, LeewayMaxTenths = 50;
    public const int LeewayBuckets = 101, LeewayBitsetBytes = 13;
}
