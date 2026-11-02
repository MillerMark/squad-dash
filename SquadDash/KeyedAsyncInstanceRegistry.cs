namespace SquadDash;

/// <summary>
/// Shares one asynchronously-created instance per semantic key. A failed creation is evicted so
/// the next user action can retry, and release is reference-safe when an older instance closes.
/// </summary>
internal sealed class KeyedAsyncInstanceRegistry<T> where T : class
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Task<T>> _entries = new(StringComparer.Ordinal);

    internal Task<T> GetOrCreateAsync(string key, Func<Task<T>> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);

        Task<T> task;
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing))
                return existing;

            task = factory();
            _entries.Add(key, task);
        }

        _ = RemoveFailedCreationAsync(key, task);
        return task;
    }

    internal void Release(string key, T instance)
    {
        lock (_sync)
        {
            if (_entries.TryGetValue(key, out var existing) &&
                existing.IsCompletedSuccessfully &&
                ReferenceEquals(existing.Result, instance))
            {
                _entries.Remove(key);
            }
        }
    }

    private async Task RemoveFailedCreationAsync(string key, Task<T> task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var existing) && ReferenceEquals(existing, task))
                    _entries.Remove(key);
            }
        }
    }
}
