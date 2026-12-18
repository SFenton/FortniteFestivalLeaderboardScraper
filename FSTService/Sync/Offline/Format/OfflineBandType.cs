using FSTService.Scraping;

namespace FSTService.Sync.Offline.Format;

/// <summary>Canonical wire indices for band leaderboard types.</summary>
public static class OfflineBandType
{
    public static int FromWire(string? value)
    {
        for (var i = 0; i < BandInstrumentMapping.AllBandTypes.Count; i++)
            if (BandInstrumentMapping.AllBandTypes[i] == value) return i;
        return -1;
    }
}
