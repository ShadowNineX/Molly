namespace Molly.Core.ModIo;

// Cache only projected display metadata, never API responses containing signed downloads.
// All clients sharing a limiter can reuse work, but only for the same credential.
internal sealed class ModIoMetadataCache(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private const int Capacity = 256;
    private const int CharacterBudget = 4 * 1024 * 1024;
    private long _characters;
    private long _sequence;
    private readonly object _sync = new();
    private readonly OrderedDictionary<(string Scope, string Path), Entry> _entries = [];
    private readonly Dictionary<(string Scope, string Path), Pending> _pending = [];
    private readonly OrderedDictionary<(string Scope, long Id), string> _lobbyNames = [];
    private readonly OrderedDictionary<(string Scope, long Id), string> _exactNames = [];

    internal void RememberExactNames(string scope, IReadOnlyList<ModIoMod> mods)
    {
        lock (_sync)
            foreach (var mod in mods) RememberName(_exactNames, scope, mod, LobbyNameIndex.ExactLimit);
    }

    internal IReadOnlyDictionary<long, string> LobbyNames(string scope, bool exactOnly = false)
    {
        lock (_sync)
        {
            var names = exactOnly ? _exactNames : _lobbyNames;
            return names.Reverse().Where(p => p.Key.Scope == scope).ToDictionary(p => p.Key.Id, p => p.Value);
        }
    }

    private static void RememberName(OrderedDictionary<(string Scope, long Id), string> names,
        string scope, ModIoMod mod, int limit)
    {
        if (mod.Id <= 0 || mod.Name.Length is 0 or > 256) return;
        var key = (scope, mod.Id);
        names.Remove(key);
        names.Add(key, mod.Name);
        if (names.Count > limit) names.RemoveAt(0);
    }

    // Different catalog queries, batch checks and details can all describe the same mod.
    public long BeginRead() => Interlocked.Increment(ref _sequence);

    public async Task<T> GetAsync<T>(string scope, string path, Func<CancellationToken, Task<T>> load,
        CancellationToken cancellationToken, bool refresh = false) where T : class
    {
        var key = (scope, path);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Pending pending;
            bool owner;
            lock (_sync)
            {
                if (!refresh && _entries.TryGetValue(key, out var entry) && clock.GetElapsedTime(entry.Created) < Lifetime)
                    return (T)entry.Value;

                owner = !_pending.TryGetValue(key, out pending!) || (refresh && !pending.Refresh);
                if (owner)
                {
                    pending = new(BeginRead(), load(cancellationToken), refresh);
                    _pending[key] = pending;
                }
            }

            try
            {
                var value = await ((Task<T>)pending.Task).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (owner) Publish(key, pending, value);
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
                    if ((owner || pending.Task.IsCanceled) && _pending.GetValueOrDefault(key) == pending)
                        _pending.Remove(key);
                }
            }
        }
    }

    private void Publish((string Scope, string Path) key, Pending pending, object value)
    {
        lock (_sync)
        {
            if (_pending.GetValueOrDefault(key) != pending) return;
            if (value is ModIoCatalogPage page)
                foreach (var mod in page.Mods) StoreMod(key.Scope, mod, pending.Sequence);
            Store(key, value, pending.Sequence);
        }
    }

    public void RememberMod(string scope, ModIoMod mod, long sequence)
    {
        lock (_sync) StoreMod(scope, mod, sequence);
    }

    private void StoreMod(string scope, ModIoMod mod, long sequence) =>
        Store((scope, ModIoQuery.Mod(mod.Id).Details.Path), mod, sequence);

    private void Store((string Scope, string Path) key, object value, long sequence)
    {
        if (_entries.TryGetValue(key, out var old) && old.Sequence > sequence) return;
        if (value is ModIoMod mod) RememberName(_lobbyNames, key.Scope, mod, 1024);
        if (_pending.TryGetValue(key, out var active) && active.Sequence <= sequence)
            _pending.Remove(key);
        if (_entries.Remove(key, out old)) _characters -= old.Characters;

        // A single large description or version history should not crowd out the entire cache.
        long cost = key.Path.Length + TextSize(value);
        if (cost > CharacterBudget / 2) return;
        long now = clock.GetTimestamp();
        while (_entries.Count > 0)
        {
            var first = _entries.GetAt(0).Value;
            if (_entries.Count < Capacity && _characters + cost <= CharacterBudget &&
                clock.GetElapsedTime(first.Created, now) < Lifetime) break;
            _characters -= first.Characters;
            _entries.RemoveAt(0);
        }
        _entries.Add(key, new(now, value, cost, sequence));
        _characters += cost;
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

    private sealed record Pending(long Sequence, Task Task, bool Refresh);
    private sealed record Entry(long Created, object Value, long Characters, long Sequence);
}
