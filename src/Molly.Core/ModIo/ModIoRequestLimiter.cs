using System.Text.Json;

namespace Molly.Core.ModIo;

internal enum ModIoEndpoint { Media, Mods, Mod, Files, File, Dependencies, Download, OtherApi }

internal sealed class ModIoRequestLimiter(TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly object _sync = new();
    private readonly Budget _keyRequests = new(60);
    private readonly Budget _oauthRequests = new(120);
    private readonly Dictionary<ModIoEndpoint, Pause> _endpoints = [];
    private Pause _global;

    // Keep API headers and the 429 decision ordered across all clients.
    public SemaphoreSlim ApiRequests { get; } = new(1, 1);
    public SemaphoreSlim Downloads { get; } = new(ModIoClient.MaximumParallelDownloads);
    public TimeProvider Clock { get; } = clock;
    public ModIoMetadataCache Metadata { get; } = new(clock);

    // All mod IDs share the same route budget. Never keep authenticated URLs as keys.
    public static ModIoEndpoint Endpoint(Uri uri)
    {
        if (uri.IdnHost is not ("api.mod.io" or "g-2475.modapi.io")) return ModIoEndpoint.Media;
        return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
        {
            ["v1", "games", _, "mods"] => ModIoEndpoint.Mods,
            ["v1", "games", _, "mods", _] => ModIoEndpoint.Mod,
            ["v1", "games", _, "mods", _, "dependencies"] => ModIoEndpoint.Dependencies,
            ["v1", "games", _, "mods", _, "files"] => ModIoEndpoint.Files,
            ["v1", "games", _, "mods", _, "files", _] => ModIoEndpoint.File,
            ["v1", "games", _, "mods", _, "files", _, "download", ..] => ModIoEndpoint.Download,
            _ => ModIoEndpoint.OtherApi
        };
    }

    public bool TryStart(ModIoEndpoint endpoint, bool oauth, out TimeSpan remaining)
    {
        lock (_sync)
        {
            long now = Clock.GetTimestamp();
            var local = _endpoints.GetValueOrDefault(endpoint).Remaining(Clock, now);
            remaining = _global.Remaining(Clock, now);
            if (local > remaining) remaining = local;
            if (remaining > TimeSpan.Zero) return false;
            if (endpoint == ModIoEndpoint.Media) return true;

            remaining = (oauth ? _oauthRequests : _keyRequests).Reserve(Clock, now);
            return remaining <= TimeSpan.Zero;
        }
    }

    public async Task PauseAsync(ModIoEndpoint endpoint, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var retry = response.Headers.RetryAfter;
        TimeSpan? wait = retry?.Delta ?? (retry?.Date is { } date ? date - Clock.GetUtcNow() : null);
        // mod.io uses zero for rolling limits. Unknown errors conservatively pause all API routes.
        TimeSpan duration = wait is { Ticks: > 0 } positive ? positive : Window;
        bool scoped = endpoint == ModIoEndpoint.Media ||
            await IsEndpointLimitAsync(response, cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            long now = Clock.GetTimestamp();
            var current = scoped ? _endpoints.GetValueOrDefault(endpoint) : _global;
            if (duration <= current.Remaining(Clock, now)) return;
            if (scoped) _endpoints[endpoint] = new(now, duration);
            else _global = new(now, duration);
        }
    }

    private async Task<bool> IsEndpointLimitAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // Never hold the API gate indefinitely for an error body. Even a canceled caller
        // must leave a cooldown in place for queued requests.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2), Clock);
        using var read = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            await response.Content.LoadIntoBufferAsync(8192, read.Token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(read.Token).ConfigureAwait(false));
            return json.RootElement is { ValueKind: JsonValueKind.Object } root &&
                root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("error_ref", out var code) && code.ValueKind == JsonValueKind.Number &&
                code.TryGetInt32(out var value) && value == 11009;
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private readonly record struct Pause(long Started, TimeSpan Duration)
    {
        public TimeSpan Remaining(TimeProvider clock, long now) =>
            Duration == TimeSpan.Zero ? TimeSpan.Zero : Duration - clock.GetElapsedTime(Started, now);
    }

    private sealed class Budget(int perMinute)
    {
        // A short interactive burst covers a lookup, version, dependencies and download.
        // Refill steadily, and also enforce the exact rolling minute after a burst.
        private const int Burst = 6;
        private readonly TimeSpan _interval = Window / perMinute;
        private readonly Queue<long> _requests = new();
        private long _last;
        private TimeSpan _debt;

        public TimeSpan Reserve(TimeProvider clock, long now)
        {
            while (_requests.TryPeek(out long oldest) && clock.GetElapsedTime(oldest, now) >= Window)
                _requests.Dequeue();

            if (_requests.Count >= perMinute) return Window - clock.GetElapsedTime(_requests.Peek(), now);
            var debt = _debt == TimeSpan.Zero ? TimeSpan.Zero : _debt - clock.GetElapsedTime(_last, now);
            var delay = debt - _interval * (Burst - 1);
            if (delay > TimeSpan.Zero) return delay;

            _last = now;
            _debt = (debt > TimeSpan.Zero ? debt : TimeSpan.Zero) + _interval;
            _requests.Enqueue(now);
            return TimeSpan.Zero;
        }
    }
}
