using System.IO.Pipes;
using System.Net;
using System.Text;
using Molly.Core.ModIo;
using Molly.Core.Steam;
using Molly.Unreal.Runtime;

namespace Molly.Core.Tests.Steam;

public sealed class LobbyTitleServerTests
{
    [Fact]
    public async Task RepeatedRowsReceiveOnePlainUnicodeTitleWithoutWaitingForTheNetwork()
    {
        int calls = 0;
        var endpoint = new LobbyTitleEndpoint(Guid.NewGuid());
        using var handler = new Handler(request =>
        {
            Interlocked.Increment(ref calls);
            Assert.Equal("api.mod.io", request.RequestUri!.Host);
            Assert.Equal("/v1/games/2475/mods/42", request.RequestUri.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":42,"name":"Dvärg & Co.","name_id":"dwarf"}""", Encoding.UTF8, "application/json")
            };
        });
        await WithServerAsync(endpoint, handler, async token =>
        {
            Assert.Equal("P", await QueryAsync(endpoint, "42", token));
            var title = await WaitForReplyAsync(endpoint, "42", token);
            Assert.Equal("TDvärg & Co.", title);
            Assert.Equal(title, await QueryAsync(endpoint, "42", token));
            Assert.Equal(1, calls);
        });
    }

    [Fact]
    public async Task ShutdownCancelsInFlightLookupAndReleasesItsPipe()
    {
        var endpoint = new LobbyTitleEndpoint(Guid.NewGuid());
        using var handler = new PendingRequest();
        await WithServerAsync(endpoint, handler, async token =>
        {
            Assert.False(handler.Started.Task.IsCompleted);
            Assert.Equal("P", await QueryAsync(endpoint, "42", token));
            await handler.Started.Task.WaitAsync(token);
        });

        await handler.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        // A new runtime can immediately take exclusive ownership of the session endpoint.
        using var next = new NamedPipeServerStream(endpoint.PipeName, PipeDirection.InOut, 1);
    }

    [Fact]
    public async Task InvalidRequestsNeverReachModIoAndMissingTitlesAreThrottled()
    {
        int calls = 0;
        var endpoint = new LobbyTitleEndpoint(Guid.NewGuid());
        using var handler = new Handler(_ =>
        {
            Interlocked.Increment(ref calls);
            return new(HttpStatusCode.NotFound);
        });
        await WithServerAsync(endpoint, handler, async token =>
        {
            foreach (var id in new[] { "", "0", "007", "-1", "2147483648", "17/other", "17?q=42", "abc" })
                Assert.Equal("X", await QueryAsync(endpoint, id, token));
            Assert.Equal(0, calls);
            Assert.Equal("X", await WaitForReplyAsync(endpoint, "17", token));
            Assert.Equal("X", await QueryAsync(endpoint, "17", token));
            Assert.Equal(1, calls);
        });
    }

    private static async Task<string> WaitForReplyAsync(LobbyTitleEndpoint endpoint, string id, CancellationToken token)
    {
        while (true)
        {
            var result = await QueryAsync(endpoint, id, token);
            if (result != "P") return result;
            await Task.Delay(30, token);
        }
    }

    private static async Task<string> QueryAsync(LobbyTitleEndpoint endpoint, string id, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", endpoint.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(token);
        await pipe.WriteAsync(Encoding.ASCII.GetBytes(id + "\n"), token);
        using var reader = new StreamReader(pipe, Encoding.UTF8);
        return (await reader.ReadLineAsync(token))!;
    }

    private static async Task WithServerAsync(LobbyTitleEndpoint endpoint, HttpMessageHandler handler, Func<CancellationToken, Task> test)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new ModIoClient(new ModIoCredential(ModIoCredentialKind.ApiKey, "fixture"), null, handler);
        var running = new LobbyTitleServer(endpoint, client).RunAsync(lifetime.Token);
        try
        {
            await test(lifetime.Token);
        }
        finally
        {
            await lifetime.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }
    }

    private sealed class PendingRequest : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.SetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Canceled.TrySetResult();
                throw;
            }
            throw new InvalidOperationException("The pending lookup should only finish by cancellation.");
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
