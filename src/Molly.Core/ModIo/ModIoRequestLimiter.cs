namespace Molly.Core.ModIo;

internal sealed class ModIoRequestLimiter(TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly object _sync = new();
    private readonly Queue<long> _keyRequests = new();
    private readonly Queue<long> _oauthRequests = new();
    private long _pauseStarted;
    private TimeSpan _pauseLength;

    // Serialize API requests through their response headers so a throttle is recorded
    // before another API request starts. File bodies stream independently.
    public SemaphoreSlim ApiRequests { get; } = new(1);
    public SemaphoreSlim Downloads { get; } = new(ModIoClient.MaximumParallelDownloads);
    public TimeProvider Clock { get; } = clock;

    public bool TryStart(bool isApi, bool oauth, out TimeSpan remaining)
    {
        lock (_sync)
        {
            long now = Clock.GetTimestamp();
            remaining = GetPauseRemaining(now);
            if (remaining > TimeSpan.Zero) return false;
            if (!isApi) return true;

            var requests = oauth ? _oauthRequests : _keyRequests;
            while (requests.TryPeek(out long oldest) && Clock.GetElapsedTime(oldest, now) >= Window)
            {
                requests.Dequeue();
            }

            if (requests.Count >= (oauth ? 120 : 60))
            {
                remaining = Window - Clock.GetElapsedTime(requests.Peek(), now);
                return false;
            }

            requests.Enqueue(now);
            return true;
        }
    }

    public void Pause(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        TimeSpan? wait = retry?.Delta ?? (retry?.Date is { } date ? date - Clock.GetUtcNow() : null);
        if (wait is null && response.Headers.TryGetValues("X-RateLimit-RetryAfter", out var values) &&
            int.TryParse(values.FirstOrDefault(), out int seconds))
        {
            wait = TimeSpan.FromSeconds(seconds);
        }

        TimeSpan duration = wait is { Ticks: > 0 } positive ? positive : Window;
        lock (_sync)
        {
            long now = Clock.GetTimestamp();
            if (duration > GetPauseRemaining(now))
            {
                _pauseStarted = now;
                _pauseLength = duration;
            }
        }
    }

    private TimeSpan GetPauseRemaining(long now) =>
        _pauseLength == TimeSpan.Zero ? TimeSpan.Zero : _pauseLength - Clock.GetElapsedTime(_pauseStarted, now);
}
