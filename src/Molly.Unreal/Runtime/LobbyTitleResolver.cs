using System.Globalization;
using System.Text;

namespace Molly.Unreal.Runtime;

/// <summary>Exchanges mod IDs and titles between a Blueprint-facing caller and a background metadata reader.</summary>
public sealed class LobbyTitleResolver
{
    internal const int Capacity = 256;
    private readonly Lock _gate = new();
    private readonly Queue<int> _pending = [];
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<int, Request> _requests = [];
    private readonly OrderedDictionary<int, string> _titles = [];

    /// <summary>Returns the original label immediately while a numeric ID is awaiting lookup.</summary>
    public string Resolve(string announced) => Lookup(announced, out _) ?? announced;

    public Task<string?> ResolveAsync(string announced)
    {
        var title = Lookup(announced, out var request);
        return request?.Completion.Task ?? Task.FromResult(title);
    }

    private string? Lookup(string announced, out Request? request)
    {
        request = null;
        if (announced.Length is 0 or > 10 || announced[0] == '0' ||
            announced.AsSpan().ContainsAnyExceptInRange('0', '9') ||
            !int.TryParse(announced, NumberStyles.None, CultureInfo.InvariantCulture, out int id))
            return null;

        lock (_gate)
        {
            if (_titles.TryGetValue(id, out var title)) return title;
            if (_requests.TryGetValue(id, out request) || _requests.Count >= Capacity) return null;
            request = new Request();
            _requests.Add(id, request);
            _pending.Enqueue(id);
            _ready.TrySetResult();
            return null;
        }
    }

    public Task WaitForPendingAsync(CancellationToken cancellationToken)
    {
        lock (_gate) return _ready.Task.WaitAsync(cancellationToken);
    }

    /// <summary>Claims a bounded batch. Always complete it, including on failure.</summary>
    public int[] TakePending(int limit = 50)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 50);
        lock (_gate)
        {
            var ids = new int[Math.Min(limit, _pending.Count)];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = _pending.Dequeue();
                _requests[ids[i]].Claimed = true;
            }
            if (ids.Length > 0 && _pending.Count == 0)
                _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return ids;
        }
    }

    /// <summary>Publishes only claimed IDs and makes missing results eligible for a later retry.</summary>
    public void Complete(IReadOnlyCollection<int> requested, IReadOnlyDictionary<int, string> titles)
    {
        lock (_gate)
        {
            foreach (int id in requested)
            {
                if (!_requests.TryGetValue(id, out var request) || !request.Claimed) continue;
                _requests.Remove(id);
                var title = titles.TryGetValue(id, out var raw) ? CleanTitle(raw) : "";
                if (title.Length > 0)
                {
                    if (_titles.Count == Capacity) _titles.RemoveAt(0);
                    _titles.Add(id, title);
                }
                request.Completion.SetResult(title.Length > 0 ? title : null);
            }
        }
    }

    private sealed class Request
    {
        public bool Claimed { get; set; }
        public TaskCompletionSource<string?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static string CleanTitle(string raw)
    {
        var result = new StringBuilder(Math.Min(raw.Length, 96));
        foreach (Rune rune in raw.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (result.Length + rune.Utf16SequenceLength > 96) break;
            result.Append(rune);
        }
        return result.ToString().Trim();
    }
}
