namespace FSTService.Sync.Offline;

/// <summary>Subject-watermark seam shared with the subject sync workstream.</summary>
public interface IOfflineSubjectWatermarkReader
{
    Task<string?> GetSubjectPositionAsync(CancellationToken ct);
}
