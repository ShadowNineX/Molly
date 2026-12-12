using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    private static readonly byte[] GoodDownload = [19, 43, 61, 89];
    private static readonly ModIoCredential Credential = new(ModIoCredentialKind.ApiKey, "test-fixture");

    [Theory]
    [InlineData(2, 2)]
    [InlineData(0, 60)]
    [InlineData(null, 60)]
    public async Task RateLimitHoldsRequestsFromBothClientsUntilCooldown(int? retryAfter, int seconds)
    {
        var clock = new ManualClock();
        var limits = new ModIoRequestLimiter(clock);
        int calls = 0;
        using var handler = new Handler(_ =>
        {
            if (Interlocked.Increment(ref calls) != 1) return Json("""{"data":[]}""");

            var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (retryAfter is int delay)
                rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(delay));
            return rateLimited;
        });
        using var first = new ModIoClient(Credential, null, handler, limits);
        using var second = new ModIoClient(new(ModIoCredentialKind.OAuthToken, "test-fallback"), null, handler, limits);
        var token = TestContext.Current.CancellationToken;

        var firstPage = first.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: token);
        var nextPage = second.BrowseAsync("", ModIoCatalogSort.MostDownloaded, 50, token);
        clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
        Assert.Equal(1, calls);
        Assert.False(firstPage.IsCompleted);
        Assert.False(nextPage.IsCompleted);

        clock.Advance(TimeSpan.FromTicks(1));
        await Task.WhenAll(firstPage, nextPage).WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 120)]
    public void BudgetAccountsForRequestsOverThePreviousMinute(bool oauth, int requestLimit)
    {
        var clock = new ManualClock();
        var limits = new ModIoRequestLimiter(clock);
        var interval = TimeSpan.FromMinutes(1) / requestLimit;
        for (int request = 0; request < requestLimit; request++)
        {
            if (request >= 6)
            {
                Assert.False(limits.TryStart(ModIoEndpoint.Mod, oauth, out var pace));
                Assert.Equal(interval, pace);
                clock.Advance(pace);
            }
            Assert.True(limits.TryStart(ModIoEndpoint.Mods, oauth, out _));
        }

        Assert.False(limits.TryStart(ModIoEndpoint.Mod, oauth, out var remaining));
        Assert.Equal(6 * interval, remaining);
        Assert.True(limits.TryStart(ModIoEndpoint.Media, oauth, out _));
        Assert.True(limits.TryStart(ModIoEndpoint.Mods, !oauth, out _));

        clock.Advance(remaining);
        Assert.True(limits.TryStart(ModIoEndpoint.Mods, oauth, out _));
    }

    [Fact]
    public async Task OversizedMetadataIsRejectedBeforeParsing()
    {
        using var handler = new Handler(_ =>
        {
            var response = Json("""{"data":[]}""");
            response.Content.Headers.ContentLength = 16 * 1024 * 1024 + 1;
            return response;
        });
        using var client = new ModIoClient(Credential, null, handler);

        var error = await Assert.ThrowsAsync<ModIoException>(() =>
            client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("too large", error.Message, StringComparison.Ordinal);
        Assert.False(error.Retryable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledMetadataHonorsTimeoutAndCallerCancellation(bool cancel)
    {
        var clock = new ManualClock();
        using var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StalledContent() });
        using var client = new ModIoClient(Credential, null, handler, new(clock));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var page = client.BrowseAsync("", ModIoCatalogSort.MostDownloaded, cancellationToken: source.Token)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(page.IsCompleted);

        if (cancel)
        {
            source.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => page);
        }
        else
        {
            clock.Advance(TimeSpan.FromSeconds(45));
            var error = await Assert.ThrowsAsync<ModIoException>(() => page);
            Assert.True(error.Retryable);
            Assert.Contains("time", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CorruptTransferRetriesThePinnedFileAndOnlyPublishesVerifiedBytes()
    {
        using var files = new TestArchives();
        var destination = Path.Combine(files.Path, "mod.zip");
        var clock = new ManualClock();
        int metadataCalls = 0;
        int transfers = 0;
        using var handler = new Handler(request =>
        {
            if (request.RequestUri!.Host == "api.mod.io")
            {
                Assert.EndsWith("/mods/42/files/81", request.RequestUri.AbsolutePath, StringComparison.Ordinal);
                metadataCalls++;
                return FileMetadata();
            }

            byte[] data = ++transfers == 1 ? [1, 2, 3, 4] : GoodDownload;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        });
        using var client = new ModIoClient(Credential, null, handler, new(clock));
        var token = TestContext.Current.CancellationToken;
        var download = client.DownloadAsync(SelectedFile(), destination, token);
        await clock.RetryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Empty(Directory.GetFiles(files.Path));

        clock.Advance(TimeSpan.FromMilliseconds(250));
        await download.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.Equal(2, metadataCalls);
        Assert.Equal(2, transfers);
        Assert.Equal(GoodDownload, await File.ReadAllBytesAsync(destination, token));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(files.Path)));
    }

    [Fact]
    public async Task FourDownloadsShareThreeTransferSlotsAcrossClients()
    {
        using var files = new TestArchives();
        var token = TestContext.Current.CancellationToken;
        var limits = new ModIoRequestLimiter(TimeProvider.System);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachedLimit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        using var handler = new Handler(async request =>
        {
            if (request.RequestUri!.Host == "api.mod.io") return FileMetadata();

            if (Interlocked.Increment(ref started) == 3) reachedLimit.TrySetResult();
            await release.Task.WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(GoodDownload) };
        });
        using var first = new ModIoClient(Credential, null, handler, limits);
        using var second = new ModIoClient(Credential, null, handler, limits);
        var downloads = Enumerable.Range(1, 4).Select(index => (index % 2 == 0 ? first : second)
            .DownloadAsync(SelectedFile(), Path.Combine(files.Path, $"{index}.zip"), token)).ToArray();
        try
        {
            await reachedLimit.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.Equal(3, started);
            Assert.All(downloads, task => Assert.False(task.IsCompleted));
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds(5), token);
        }

        Assert.Equal(4, started);
        Assert.Equal(4, Directory.GetFiles(files.Path).Length);
    }

    [Fact]
    public async Task CacheDetectsSameSizeDamageEvenWhenFileStillExists()
    {
        using var files = new TestArchives();
        var staged = Path.Combine(files.Path, "candidate.zip");
        var destination = Path.Combine(files.Path, "cached.zip");
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(staged, GoodDownload, token);
        await ModIoArchiveCache.PublishAsync(staged, destination, token);
        Assert.True(ModIoArchiveCache.IsUsable(destination, token));

        await File.WriteAllBytesAsync(destination, [19, 43, 61, 88], token);
        Assert.False(ModIoArchiveCache.IsUsable(destination, token));
    }

    [Theory]
    [InlineData(".zip", true)]
    [InlineData(".pak", true)]
    [InlineData(".zip", false)]
    [InlineData(".pak", false)]
    public async Task LocalAndLegacyCachesRejectUnreadableArchives(string extension, bool matchingHash)
    {
        using var files = new TestArchives();
        var token = TestContext.Current.CancellationToken;
        var data = new byte[512];
        var name = matchingHash ? $"local-{Convert.ToHexStringLower(SHA256.HashData(data))}" : "corrupt";
        var path = Path.Combine(files.Path, name + extension);
        await File.WriteAllBytesAsync(path, data, token);

        Assert.False(ModIoArchiveCache.IsUsable(path, token));
    }

    [Fact]
    public async Task RemovedFileDoesNotRetryOrReplaceExistingArchive()
    {
        using var files = new TestArchives();
        var destination = Path.Combine(files.Path, "cached.zip");
        int requests = 0;
        using var handler = new Handler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllBytesAsync(destination, GoodDownload, token);

        var failure = await Assert.ThrowsAsync<ModIoException>(() => client.DownloadArchiveAsync(SelectedFile(), destination, token));

        Assert.Equal(HttpStatusCode.NotFound, failure.StatusCode);
        Assert.Equal(1, requests);
        Assert.Equal(GoodDownload, await File.ReadAllBytesAsync(destination, token));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(files.Path)));
    }

    private static ModIoResolvedMod SelectedFile() => new(
        new(42, "Test mod", "test-mod", "", "https://mod.io/g/drg/m/test-mod", 82, "2.0"),
        new(81, "mod.zip", "1.0", GoodDownload.Length), []);

    private static HttpResponseMessage FileMetadata() => Json($$"""
        {"id":81,"mod_id":42,"filename":"mod.zip","filesize":{{GoodDownload.Length}},
         "filehash":{"md5":"{{Convert.ToHexString(MD5.HashData(GoodDownload))}}"},
         "download":{"binary_url":"https://files.modcdn.io/test-mod"} }
        """);

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : this(request => Task.FromResult(send(request))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    private sealed class StalledContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The response must be read with cancellation.");

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TestArchives : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("molly-download-test-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<Timer> _timers = [];
        private long _ticks;
        public TaskCompletionSource RetryScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            lock (_sync)
            {
                var timer = new Timer(callback, state, _ticks + dueTime.Ticks);
                _timers.Add(timer);
                if (dueTime == TimeSpan.FromMilliseconds(250)) RetryScheduled.TrySetResult();
                return timer;
            }
        }

        public void Advance(TimeSpan by)
        {
            Timer[] ready;
            lock (_sync)
            {
                _ticks += by.Ticks;
                ready = _timers.Where(timer => timer.Deadline <= _ticks).ToArray();
                _timers.RemoveAll(timer => timer.Deadline <= _ticks);
            }

            foreach (var timer in ready) timer.Fire();
        }

        private sealed class Timer(TimerCallback callback, object? state, long deadline) : ITimer
        {
            private int _disposed;
            public long Deadline { get; } = deadline;
            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0) callback(state);
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
