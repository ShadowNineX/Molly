namespace Molly.Core.ModIo;

// Cache only projected display metadata, never API responses containing signed downloads.
// All clients sharing a limiter can reuse work, but only for the same credential.
internal sealed class ModIoMetadataCache(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private const int Capacity = 256;
    private const int CharacterBudget = 4 * 1024 * 1024;
    private long _characters;
    private readonly object _sync = new();
    private readonly OrderedDictionary<(string Scope, string Path), Entry> _entries = [];
    private readonly Dictionary<(string Scope, string Path), Task> _pending = [];

    public async Task<T> GetAsync<T>(string scope, string path, Func<CancellationToken, Task<T>> load,
        CancellationToken cancellationToken) where T : class
    {
        var key = (scope, path);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<T> task;
            bool owner;
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var entry) && clock.GetElapsedTime(entry.Created) < Lifetime)
                    return (T)entry.Value;

                owner = !_pending.TryGetValue(key, out var active);
                if (owner)
                {
                    task = load(cancellationToken);
                    _pending.Add(key, task);
                }
                else task = (Task<T>)active!;
            }

            try
            {
                var value = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (owner) Remember(scope, path, value);
                return value;
            }
            catch (OperationCanceledException) when (!owner && !cancellationToken.IsCancellationRequested)
            {
                // A superseded search canceled the original request. A live waiter can take over.
            }
            finally
            {
                lock (_sync)
                {
                    if ((owner || task.IsCanceled) && _pending.GetValueOrDefault(key) == task)
                        _pending.Remove(key);
                }
            }
        }
    }

    public void Remember(string scope, string path, object value)
    {
        // A single large description or version history should not crowd out the entire cache.
        long cost = path.Length + TextSize(value);
        if (cost > CharacterBudget / 2) return;
        lock (_sync)
        {
            long now = clock.GetTimestamp();
            if (_entries.Remove((scope, path), out var old)) _characters -= old.Characters;
            while (_entries.Count > 0)
            {
                var first = _entries.GetAt(0).Value;
                if (_entries.Count < Capacity && _characters + cost <= CharacterBudget &&
                    clock.GetElapsedTime(first.Created, now) < Lifetime) break;
                _characters -= first.Characters;
                _entries.RemoveAt(0);
            }
            _entries.Add((scope, path), new(now, value, cost));
            _characters += cost;
        }
    }

    private static long TextSize(object value) => value switch
    {
        ModIoMod mod => 128L + mod.Name.Length + mod.Slug.Length + mod.Summary.Length + mod.ProfileUrl.Length +
            (mod.Description?.Length ?? 0) + (mod.ThumbnailUrl?.Length ?? 0) + (mod.Version?.Length ?? 0) +
            (mod.WindowsFile?.Name.Length ?? 0) + mod.MediaLinks.Sum(uri => (long)uri.OriginalString.Length) +
            mod.Screenshots.Sum(image => (long)image.Preview.OriginalString.Length + image.Original.OriginalString.Length),
        ModIoCatalogPage page => page.Mods.Sum(TextSize),
        IReadOnlyList<ModIoFile> files => files.Sum(file => 32L + file.Name.Length + (file.Version?.Length ?? 0)),
        _ => CharacterBudget
    };

    private sealed record Entry(long Created, object Value, long Characters);
}
