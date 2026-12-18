using Npgsql;
using FSTService.Sync.Offline;

namespace FSTService.Sync.Subjects;

/// <summary>Subject watermark reader shared by every host mode.</summary>
public sealed class OfflineSubjectWatermarkReader(NpgsqlDataSource source) : IOfflineSubjectWatermarkReader
{
    public async Task<string?> GetSubjectPositionAsync(CancellationToken ct)
    {
        await using var conn = await source.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT epoch,revision FROM sync_offline_watermark WHERE key='offline-subjects'", conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && reader.GetInt64(1) > 0 ? $"s{reader.GetInt32(0)}.{reader.GetInt64(1)}" : null;
    }
}
