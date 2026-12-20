using System.Collections.Concurrent;

namespace FSTService.Sync.Subjects;

/// <summary>Shared publication-scoped deferrals, discarded when the publication advances.</summary>
public sealed class OfflineSubjectDeferralTracker
{
    private readonly ConcurrentDictionary<(short Kind, string Id), long> _deferred = new();
    public void Defer(OfflineSubjectKey key, long publication) => _deferred[(key.Kind, key.Id)] = publication;
    public bool IsDeferred(OfflineSubjectKey key, long publication) => _deferred.TryGetValue((key.Kind, key.Id), out var prior) && prior == publication;
    public void Clear(OfflineSubjectKey key) => _deferred.TryRemove((key.Kind, key.Id), out _);
    public void Advance(long publication) { foreach (var pair in _deferred) if (pair.Value != publication) _deferred.TryRemove(pair.Key, out _); }
}
