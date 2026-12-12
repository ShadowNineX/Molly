using System.IO.Pipes;
using System.Net;
using System.Text;
using Molly.Core.ModIo;
using Molly.Unreal.Runtime;

namespace Molly.Core.Steam;

// One short request per connection. Only numeric IDs cross from UE4SS, and the reply never waits on mod.io.
internal sealed class LobbyTitleServer(LobbyTitleEndpoint endpoint, ModIoClient client)
{
    private readonly LobbyTitleResolver _resolver = new();
    private readonly OrderedDictionary<int, long> _retryAfter = [];
    private readonly Lock _gate = new();

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var worker = FetchTitlesAsync(lifetime);
        try
        {
            using var pipe = new NamedPipeServerStream(endpoint.PipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            while (true)
            {
                await pipe.WaitForConnectionAsync(lifetime.Token).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(1));
                    await ReplyAsync(pipe, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    // A client may close while a row is being replaced.
                }
                finally
                {
                    pipe.Disconnect();
                }
            }
        }
        finally
        {
            lifetime.Cancel();
            await worker.ConfigureAwait(false);
        }
    }

    private async Task ReplyAsync(Stream pipe, CancellationToken token)
    {
        var request = new byte[11];
        int length = 0;
        while (length < request.Length)
        {
            var count = await pipe.ReadAsync(request.AsMemory(length), token).ConfigureAwait(false);
            if (count == 0) return;
            length += count;
            if (request.AsSpan(0, length).Contains((byte)'\n')) break;
        }

        string response = "X";
        if (request[length - 1] == '\n' && length > 1 && request[0] != '0' &&
            !request.AsSpan(0, length - 1).ContainsAnyExceptInRange((byte)'0', (byte)'9') &&
            int.TryParse(request.AsSpan(0, length - 1), out var id))
        {
            var name = Encoding.ASCII.GetString(request, 0, length - 1);
            lock (_gate)
            {
                if (_retryAfter.GetValueOrDefault(id) <= Environment.TickCount64)
                {
                    var title = _resolver.Resolve(name);
                    response = title == name ? "P" : "T" + title;
                }
            }
        }

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(response + "\n"), token).ConfigureAwait(false);
        // Wait for the reader to close before disconnecting and discarding the pipe buffers.
        await pipe.ReadAsync(request.AsMemory(0, 1), token).ConfigureAwait(false);
    }

    private async Task FetchTitlesAsync(CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        try
        {
            while (true)
            {
                await _resolver.WaitForPendingAsync(token).ConfigureAwait(false);
                // Allow the other rows in this hover to join a single mod.io request.
                await Task.Delay(150, token).ConfigureAwait(false);
                await ResolveBatchAsync(_resolver.TakePending(), token).ConfigureAwait(false);
            }
        }
        finally
        {
            lifetime.Cancel();
        }
    }

    private async Task ResolveBatchAsync(int[] ids, CancellationToken token)
    {
        var titles = new Dictionary<int, string>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var lookup = client.CreateBatchLookup(ids.Select(id => (long)id));
            foreach (int id in ids)
            {
                try
                {
                    var mod = await lookup(id, timeout.Token).ConfigureAwait(false);
                    if (mod.Id == id) titles.Add(id, mod.Name);
                }
                catch (ModIoException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                {
                    // One private or removed mod must not discard the rest of the batch.
                }
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or IOException)
        {
            // Leave the numeric label visible. The client owns the retry and rate-limit policy.
        }
        finally
        {
            lock (_gate)
            {
                foreach (var id in ids)
                {
                    if (titles.ContainsKey(id)) continue;
                    if (_retryAfter.Count >= 256) _retryAfter.RemoveAt(0);
                    _retryAfter[id] = Environment.TickCount64 + 30_000;
                }
                _resolver.Complete(ids, titles);
            }
        }
    }

}
