using System.Text.Json.Serialization;
using FSTService.Sync.Offline;

namespace FSTService.Sync.Subjects;

/// <summary>Internal subject shard revisions; only wire fields are exposed to clients.</summary>
public sealed record OfflineSubjectShard(string Key, string Sha256, int WireBytes, int RawBytes, int Rows, long Rev)
{
    public OfflineShard Wire => new(Key, Sha256, WireBytes, RawBytes, Rows);
}
public sealed record OfflineSubjectRemoval(string Key, long Rev);
public sealed record OfflineSubjectManifest(int V, long BaseRevision, OfflineSubjectShard[] Shards, OfflineSubjectRemoval[] Removed);
public sealed record OfflineSubjectReadResult(OfflineSubjectKey Key, bool Registered, int? Epoch, long? Revision, long? PublicationId, string? Status, OfflineSubjectManifest? Manifest);
public sealed record OfflineSubjectQueueItem(OfflineSubjectKey Key, short Priority, DateTimeOffset EnqueuedAt);
public sealed record OfflineSubjectWatermark(int Epoch, long Revision);

public sealed record OfflineSubjectsResponse(
    [property: JsonPropertyName("syncVersion")] int SyncVersion,
    [property: JsonPropertyName("appVersion")] string AppVersion,
    [property: JsonPropertyName("cursor")] string Cursor,
    [property: JsonPropertyName("subjects")] IReadOnlyDictionary<string, OfflineSyncManifestPayload> Subjects);

/// <summary>Delta/reset interpretation shared by the endpoint and tests.</summary>
public static class OfflineSubjectManifestPolicy
{
    public static OfflineSyncManifestPayload Build(OfflineSubjectReadResult? row, SyncCursor cursor)
    {
        if (row is null) return Status("unavailable", 60);
        if (!row.Registered) return Status("not_registered", null, true);
        if (row.Status != "ready" || row.Manifest is null || !row.Epoch.HasValue || !row.Revision.HasValue || !row.PublicationId.HasValue)
            return Status("building", 30);
        var m = row.Manifest;
        var current = row.Revision.Value;
        var reset = !cursor.TryGetRevision(row.Key.WireKey, $"s{row.Epoch}", out var c) || c < m.BaseRevision || c > current;
        var shards = reset ? m.Shards : c == current ? [] : m.Shards.Where(s => s.Rev > c).ToArray();
        var removed = reset || c == current ? Array.Empty<string>() : m.Removed.Where(s => s.Rev > c).Select(s => s.Key).ToArray();
        return new(1, "ready", reset, false, row.PublicationId, null, $"s{row.Epoch}.{current}", 60, null,
            shards.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => s.Wire).ToArray(), removed.Order(StringComparer.Ordinal).ToArray());
    }

    public static OfflineSyncManifestPayload Status(string status, int? retry, bool purge = false) =>
        new(1, status, false, purge, null, null, null, 60, retry, [], []);

    public static OfflineSubjectManifest Merge(OfflineSubjectManifest? previous, OfflineSubjectShard[] shards, long revision)
    {
        var old = previous?.Shards.ToDictionary(s => s.Key, StringComparer.Ordinal) ?? new();
        var removed = previous?.Removed.ToDictionary(s => s.Key, StringComparer.Ordinal) ?? new();
        var current = shards.Select(s =>
        {
            removed.Remove(s.Key);
            return old.TryGetValue(s.Key, out var p) && p.Sha256 == s.Sha256 && p.Rows == s.Rows ? s with { Rev = p.Rev } : s with { Rev = revision };
        }).OrderBy(s => s.Key, StringComparer.Ordinal).ToArray();
        var keys = current.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var oldShard in old.Values.Where(s => !keys.Contains(s.Key))) removed[oldShard.Key] = new(oldShard.Key, revision);
        return new(1, previous?.BaseRevision ?? revision, current, removed.Values.OrderBy(s => s.Key, StringComparer.Ordinal).ToArray());
    }

    public static bool Same(OfflineSubjectManifest? previous, OfflineSubjectShard[] shards, long? previousPublication, long publication, int? epoch) =>
        previous is not null && previousPublication == publication && epoch == OfflineSubjectSchema.Epoch
        && previous.Shards.Length == shards.Length
        && shards.All(s => previous.Shards.Any(p => p.Key == s.Key && p.Sha256 == s.Sha256 && p.Rows == s.Rows));
}
