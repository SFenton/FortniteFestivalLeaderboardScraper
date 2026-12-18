using System.Text.Json.Serialization;

namespace FSTService.Sync.Offline;

/// <summary>Unified nullable manifest wire payload.</summary>
public sealed record OfflineSyncManifestPayload(
    [property: JsonPropertyName("schemaVersion"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int SchemaVersion,
    [property: JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string Status,
    [property: JsonPropertyName("reset"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool Reset,
    [property: JsonPropertyName("purge"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool Purge,
    [property: JsonPropertyName("publicationId"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? PublicationId,
    [property: JsonPropertyName("dirEpoch"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? DirEpoch,
    [property: JsonPropertyName("position"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Position,
    [property: JsonPropertyName("minIntervalSec"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int MinIntervalSec,
    [property: JsonPropertyName("retryAfterSec"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? RetryAfterSec,
    [property: JsonPropertyName("shards"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] OfflineShard[] Shards,
    [property: JsonPropertyName("removed"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string[] Removed);
