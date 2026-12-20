namespace FSTService.Sync;

/// <summary>Shares lazily obtained, immutable state across one sync request.</summary>
public sealed class SyncRequestState
{
    private readonly Dictionary<Type, object> _values = new();

    /// <summary>Gets or creates a single value of each type.</summary>
    public T GetOrCreate<T>(Func<T> factory) where T : class
    {
        if (_values.TryGetValue(typeof(T), out var value))
            return (T)value;
        var created = factory();
        _values.Add(typeof(T), created);
        return created;
    }
}
