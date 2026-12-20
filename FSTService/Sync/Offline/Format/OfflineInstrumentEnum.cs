using FSTService.Scraping;

namespace FSTService.Sync.Offline.Format;

/// <summary>Maps canonical and Epic instrument identifiers to wire ordinals.</summary>
public static class OfflineInstrumentEnum
{
    public static int FromCanonical(string? instrument)
    {
        if (instrument is null) return -1;
        for (var i = 0; i < ComboIds.CanonicalOrder.Count; i++)
            if (ComboIds.CanonicalOrder[i] == instrument) return i;
        return -1;
    }

    public static int FromEpic(int? instrument) =>
        instrument.HasValue ? FromCanonical(BandInstrumentMapping.ToLeaderboardType(instrument.Value)) : -1;
}
