using System.Text;
using System.Text.Json;
using FSTService.Api;
using FSTService.Persistence;
using FSTService.Scraping;
using FSTService.Sync.Offline;
using FSTService.Sync.Offline.Format;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Npgsql;

namespace FSTService.Sync.Subjects;

/// <summary>Builds publication-pinned subject artifacts outside the commit transaction.</summary>
public sealed class OfflineSubjectArtifactBuilder(NpgsqlDataSource source, IMetaDatabase meta, GlobalLeaderboardPersistence persistence,
    IOptions<JsonOptions> json, PublicReadGateService gate, ImprovementNotificationService? notifications = null)
{
    public sealed record Artifact(string Key, byte[] Json, int Rows);
    public sealed record BuildResult(string Status, long? Publication, Artifact[] Artifacts, DateTimeOffset? StartFreeze = null);
    public const string Built = "built", NotRegistered = "not_registered", SourceNotPublished = "source_not_published", PointerMoved = "pointer_moved";

    internal bool IsPublicationCurrent(long publication) =>
        !gate.IsFrozen && meta.GetPublicationPointerState().CurrentPublicationId == publication && !meta.GetPublicReadFreezeState().IsFrozen;

    private bool StillPinned(long publication, DateTimeOffset? startFreeze)
    {
        var freeze = meta.GetPublicReadFreezeState();
        return !gate.IsFrozen && !freeze.IsFrozen && freeze.StateUpdatedAtUtc == startFreeze
            && meta.GetPublicationPointerState().CurrentPublicationId == publication;
    }

    public BuildResult Build(OfflineSubjectKey subject, CancellationToken ct)
    {
        if (gate.IsFrozen) return new(PointerMoved, null, []);
        var publication = meta.GetPublicationPointerState().CurrentPublicationId;
        var startFreeze = meta.GetPublicReadFreezeState();
        if (startFreeze.IsFrozen || !publication.HasValue) return new(PointerMoved, null, []);
        var pin = publication.Value;
        var artifacts = new List<Artifact>();
        if (subject.Kind == 0)
        {
            if (!meta.IsAccountRegistered(subject.Id)) return new(NotRegistered, pin, [], startFreeze.StateUpdatedAtUtc);
            var player = meta.GetCachedResponse(pin, $"player:{subject.Id}:::");
            if (player is null) return new(StillPinned(pin, startFreeze.StateUpdatedAtUtc) ? SourceNotPublished : PointerMoved, pin, [], startFreeze.StateUpdatedAtUtc);
            var scores = PlayerScoresFstcEncoder.Encode(player.Value.Json, pin, json.Value.SerializerOptions);
            artifacts.Add(new("p.scores", scores.Json, scores.Rows));
            var rankings = new Dictionary<string, object>();
            var histories = new Dictionary<string, object>();
            var rivals = new Dictionary<string, Dictionary<string, JsonElement>>();
            foreach (var instrument in ComboIds.CanonicalOrder)
            {
                ct.ThrowIfCancellationRequested();
                var ranking = SubjectArtifactResponses.AccountRanking(persistence, meta, instrument, subject.Id);
                if (ranking is not null) rankings[instrument] = ranking;
                histories[instrument] = SubjectArtifactResponses.RankHistory(persistence, instrument, subject.Id);
                var methods = new Dictionary<string, JsonElement>();
                foreach (var method in LeaderboardRivalsCalculator.RankMethods)
                {
                    var cached = meta.GetCachedResponse(pin, $"lb-rivals:{subject.Id}:{instrument}:{method}");
                    if (cached is not null) methods[method] = Raw(cached.Value.Json);
                }
                if (methods.Count > 0) rivals[instrument] = methods;
            }
            Add(artifacts, "p.rankings", new { instruments = rankings }, pin);
            Add(artifacts, "p.rank_history", new { days = 30, instruments = histories }, pin);
            var history = meta.GetCachedResponse(pin, $"history:v2:{subject.Id}");
            if (history is not null) Add(artifacts, "p.score_history", Raw(history.Value.Json), pin);
            var groups = new Dictionary<string, object>();
            foreach (var group in new[] { "all", "duos", "trios", "quads" })
                groups[group] = persistence.GetPlayerBandsList(subject.Id, group, 1, null);
            Add(artifacts, "p.bands", new { groups }, pin);
            var bandSongEntries = meta.GetAllSongBandLeaderboardEntriesForAccount(subject.Id);
            var bandSongNames = meta.GetDisplayNames(
                bandSongEntries.Values.SelectMany(byType => byType.Values.SelectMany(entry => entry.Members.Select(member => member.AccountId))));
            Add(artifacts, "p.band_song_scores", BuildBandSongScoresDoc(bandSongEntries, bandSongNames), pin);
            if (notifications is not null)
                Add(artifacts, "p.notifications", notifications.GetPlayerNotifications(subject.Id, limit: null, includeExpired: false), pin);
            var all = meta.GetCachedResponse(pin, $"rivals-all:{subject.Id}");
            if (all is not null) AddRivalsAllArtifacts(artifacts, all.Value.Json, pin, json.Value.SerializerOptions);
            if (rivals.Count > 0) Add(artifacts, "p.rivals_lb", new { instruments = rivals }, pin);
        }
        else
        {
            var band = ResolveBand(subject.Id);
            if (band is null) return new(NotRegistered, pin, [], startFreeze.StateUpdatedAtUtc);
            var (bandType, teamKey) = band.Value;
            var scopes = new[] { "" }.Concat(meta.GetBandTeamScopeCombos(bandType, teamKey)).Distinct(StringComparer.Ordinal).ToArray();
            var profiles = new Dictionary<string, object>();
            var rows = new Dictionary<string, object>();
            var histories = new Dictionary<string, object>();
            var extremes = new Dictionary<string, object>();
            foreach (var scope in scopes)
            {
                ct.ThrowIfCancellationRequested();
                var combo = scope == "" ? null : scope;
                if (gate.IsFrozen) return new(PointerMoved, pin, [], startFreeze.StateUpdatedAtUtc);
                object? profile;
                try { profile = SubjectArtifactResponses.BandProfile(meta, persistence, bandType, teamKey, combo, requirePublicationUnfrozen: true); }
                catch (PublicationFreezeBlockedException) { return new(PointerMoved, pin, [], startFreeze.StateUpdatedAtUtc); }
                if (profile is not null) profiles[scope] = profile;
                var songRows = SubjectArtifactResponses.BandSongRows(meta, bandType, teamKey, combo);
                if (songRows is not null) rows[scope] = songRows;
                else if (scope == "") return new(StillPinned(pin, startFreeze.StateUpdatedAtUtc) ? SourceNotPublished : PointerMoved, pin, [], startFreeze.StateUpdatedAtUtc);
                histories[scope] = SubjectArtifactResponses.BandRankHistory(meta, bandType, teamKey, combo);
                var bestWorst = SubjectArtifactResponses.BandExtremes(meta, bandType, teamKey, combo);
                if (bestWorst is not null) extremes[scope] = bestWorst;
            }
            if (profiles.Count > 0) Add(artifacts, "b.profile", new { bandType, teamKey, scopes = profiles }, pin);
            Add(artifacts, "b.song_rows", new { bandType, teamKey, scopes = rows }, pin);
            Add(artifacts, "b.rank_history", new { days = 30, bandType, teamKey, scopes = histories }, pin);
            if (extremes.Count > 0) Add(artifacts, "b.extremes", new { limit = 5, bandType, teamKey, scopes = extremes }, pin);
        }
        if (!StillPinned(pin, startFreeze.StateUpdatedAtUtc)) return new(PointerMoved, pin, [], startFreeze.StateUpdatedAtUtc);
        return new(Built, pin, artifacts.ToArray(), startFreeze.StateUpdatedAtUtc);
    }

    private (string, string)? ResolveBand(string id)
    {
        using var conn = source.OpenConnection();
        using var cmd = new NpgsqlCommand("SELECT band_type,team_key FROM registered_bands WHERE band_id=@id LIMIT 1", conn);
        cmd.Parameters.AddWithValue("id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var bandType = reader.GetString(0); var teamKey = reader.GetString(1);
        if (BandIdentity.CreateBandId(bandType, teamKey) != id) throw new InvalidDataException($"Registered band ID mismatch: {id}");
        return (bandType, teamKey);
    }

    internal static object BuildBandSongScoresDoc(
        IReadOnlyDictionary<string, Dictionary<string, SongBandLeaderboardEntryDto>> entriesBySong,
        IReadOnlyDictionary<string, string> names)
    {
        var mappedBandSongs = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        foreach (var (songId, byType) in entriesBySong)
        {
            var mappedByType = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var (bandType, entry) in byType)
                mappedByType[bandType] = MapSongBandLeaderboardEntry(entry, names);
            mappedBandSongs[songId] = mappedByType;
        }
        return new { songs = mappedBandSongs };
    }

    private static object MapSongBandLeaderboardEntry(
        SongBandLeaderboardEntryDto entry,
        IReadOnlyDictionary<string, string> names) => new
        {
            entry.BandId,
            entry.BandType,
            entry.TeamKey,
            entry.ComboId,
            Members = entry.Members.Select(member => new
            {
                member.AccountId,
                DisplayName = names.GetValueOrDefault(member.AccountId),
                member.Instruments,
                member.Score,
                member.Accuracy,
                member.IsFullCombo,
                member.Stars,
                member.Difficulty,
                member.Season,
            }).ToList(),
            entry.Score,
            entry.Rank,
            entry.Accuracy,
            entry.IsFullCombo,
            entry.Stars,
            entry.Difficulty,
            entry.Season,
            entry.Percentile,
            entry.EndTime,
        };

    private static JsonElement Raw(byte[] value) => JsonSerializer.Deserialize<JsonElement>(value);
    internal static byte[] SerializeArtifact(string key, object body, long publication, JsonSerializerOptions options)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = options.Encoder }))
        {
            writer.WriteStartObject(); writer.WriteString("fmt", "fstc/1"); writer.WriteString("domain", "offline-subjects");
            writer.WriteString("shard", key); writer.WriteNumber("pub", publication); writer.WriteNull("dirEpoch");
            writer.WritePropertyName("doc");
            if (body is JsonElement raw) writer.WriteRawValue(raw.GetRawText(), skipInputValidation: true);
            else JsonSerializer.Serialize(writer, body, options);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private void Add(List<Artifact> artifacts, string key, object body, long publication) =>
        artifacts.Add(new(key, SerializeArtifact(key, body, publication, json.Value.SerializerOptions), 1));

    internal static void AddRivalsAllArtifacts(List<Artifact> artifacts, byte[] cachedJson, long publication, JsonSerializerOptions options,
        int maxRawBytes = OfflineSyncLimits.MaxRawBytes, int partTargetRawBytes = 8 * 1024 * 1024)
    {
        var full = SerializeArtifact("p.rivals_all", Raw(cachedJson), publication, options);
        if (full.Length <= maxRawBytes && OfflineShardWriter.Gzip(full).Length <= OfflineSyncLimits.MaxWireBytes)
        {
            artifacts.Add(new("p.rivals_all", full, 1));
            return;
        }
        using var doc = JsonDocument.Parse(cachedJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("combos", out var combosEl)
            || combosEl.ValueKind != JsonValueKind.Array
            || combosEl.GetArrayLength() == 0)
            throw new InvalidDataException($"p.rivals_all exceeds offline blob limits ({full.Length} raw bytes) and cannot be partitioned by combos.");
        var combos = combosEl.EnumerateArray().Select(static x => x.Clone()).ToArray();
        var baseProps = doc.RootElement.EnumerateObject()
            .Where(static p => p.Name != "combos")
            .Select(static p => (p.Name, Value: p.Value.Clone()))
            .ToArray();
        byte[] SerializePart(string key, List<JsonElement> items)
        {
            using var bodyStream = new MemoryStream();
            using (var w = new Utf8JsonWriter(bodyStream, new JsonWriterOptions { Encoder = options.Encoder }))
            {
                w.WriteStartObject();
                foreach (var (name, value) in baseProps) { w.WritePropertyName(name); value.WriteTo(w); }
                w.WritePropertyName("combos");
                w.WriteStartArray();
                foreach (var item in items) item.WriteTo(w);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return SerializeArtifact(key, Raw(bodyStream.ToArray()), publication, options);
        }
        var part = 0;
        var batch = new List<JsonElement>();
        byte[]? batchBytes = null;
        foreach (var combo in combos)
        {
            var key = $"p.rivals_all:p{part}";
            batch.Add(combo);
            var candidate = SerializePart(key, batch);
            if (candidate.Length <= partTargetRawBytes)
            {
                batchBytes = candidate;
                continue;
            }
            if (batch.Count == 1)
            {
                artifacts.Add(new(key, candidate, 1));
                batch.Clear();
                batchBytes = null;
                part++;
                continue;
            }
            batch.RemoveAt(batch.Count - 1);
            artifacts.Add(new(key, batchBytes ?? SerializePart(key, batch), 1));
            part++;
            batch.Clear();
            batch.Add(combo);
            batchBytes = SerializePart($"p.rivals_all:p{part}", batch);
        }
        if (batch.Count > 0)
            artifacts.Add(new($"p.rivals_all:p{part}", batchBytes ?? SerializePart($"p.rivals_all:p{part}", batch), 1));
    }
}
