using System.Globalization;
using Molly.Unreal.Runtime;

namespace Molly.Unreal.Tests.Runtime;

public sealed class LobbyTitleResolverTests
{
    [Fact]
    public void OnlyCanonicalPositiveIdsAreQueuedAndRepeatedReadsCoalesce()
    {
        var resolver = new LobbyTitleResolver();
        foreach (string input in new[] { "", "0", "007", "-1", "+1", " 7", "12\0", "2147483648", "name;V;1" })
            Assert.Equal(input, resolver.Resolve(input));

        Assert.Equal("42", resolver.Resolve("42"));
        Assert.Equal("42", resolver.Resolve("42"));
        int[] batch = resolver.TakePending();
        Assert.Equal([42], batch);
        Assert.Equal("42", resolver.Resolve("42"));
        Assert.Empty(resolver.TakePending());

        resolver.Complete(batch, new Dictionary<int, string> { [42] = " Dvärg\r\n🚀 ", [99] = "Unrequested" });
        Assert.Equal("Dvärg🚀", resolver.Resolve("42"));
        Assert.Equal("99", resolver.Resolve("99"));
        Assert.Equal([99], resolver.TakePending());
    }

    [Fact]
    public void CompletingAnUnclaimedIdDoesNotPublishOrRequeueIt()
    {
        var resolver = new LobbyTitleResolver();
        resolver.Resolve("5");
        resolver.Resolve("8");
        Assert.Equal([5], resolver.TakePending(1));

        resolver.Complete([5, 8], new Dictionary<int, string> { [5] = "First", [8] = "Too early" });
        Assert.Equal("First", resolver.Resolve("5"));
        Assert.Equal("8", resolver.Resolve("8"));
        resolver.Complete([8], new Dictionary<int, string>());
        Assert.Equal("8", resolver.Resolve("8"));

        var batch = resolver.TakePending();
        Assert.Equal([8], batch);
        resolver.Complete(batch, new Dictionary<int, string> { [8] = "Second" });
        Assert.Equal("Second", resolver.Resolve("8"));
    }

    [Fact]
    public async Task IdleWorkerWakesOnNewRequestsAndRemainsReadyUntilTheQueueDrains()
    {
        var token = TestContext.Current.CancellationToken;
        var resolver = new LobbyTitleResolver();
        var ready = resolver.WaitForPendingAsync(token);
        resolver.Resolve("label");
        Assert.False(ready.IsCompleted);
        resolver.Resolve("1");
        resolver.Resolve("2");
        await ready;
        Assert.Equal([1], resolver.TakePending(1));
        Assert.True(resolver.WaitForPendingAsync(token).IsCompletedSuccessfully);
        Assert.Equal([2], resolver.TakePending());
        using var cancel = new CancellationTokenSource();
        var idle = resolver.WaitForPendingAsync(cancel.Token);
        Assert.False(idle.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle);
    }

    [Fact]
    public async Task ConcurrentReadersShareOneRequestAndCanRetryAfterFailure()
    {
        var resolver = new LobbyTitleResolver();
        var token = TestContext.Current.CancellationToken;
        var first = resolver.ResolveAsync("42");
        var batch = resolver.TakePending();
        var second = resolver.ResolveAsync("42");
        Assert.False(first.IsCompleted);
        Assert.Empty(resolver.TakePending());
        Assert.Null(await resolver.ResolveAsync("0042").WaitAsync(token));
        resolver.Complete(batch, new Dictionary<int, string>());
        Assert.Null(await first.WaitAsync(token));
        Assert.Null(await second.WaitAsync(token));

        var retry = resolver.ResolveAsync("42");
        resolver.Complete(resolver.TakePending(), new Dictionary<int, string> { [42] = " Dvärg\r\n" });
        Assert.Equal("Dvärg", await retry.WaitAsync(token));
        Assert.Equal("Dvärg", await resolver.ResolveAsync("42").WaitAsync(token));
        Assert.Empty(resolver.TakePending());
    }

    [Fact]
    public void MissingAndEmptyResultsCanRetryWithoutReplacingTheFallback()
    {
        var resolver = new LobbyTitleResolver();
        resolver.Resolve("5");
        resolver.Resolve("8");
        resolver.Complete(resolver.TakePending(), new Dictionary<int, string> { [8] = " \n\t " });
        Assert.Equal("5", resolver.Resolve("5"));
        Assert.Equal("8", resolver.Resolve("8"));
        Assert.Equal([5], resolver.TakePending(1));
        Assert.Equal([8], resolver.TakePending(1));
    }

    [Fact]
    public void QueueBatchesAndRetainedTitlesAreBounded()
    {
        var resolver = new LobbyTitleResolver();
        for (int id = 1; id <= 257; id++) resolver.Resolve(id.ToString(CultureInfo.InvariantCulture));

        int count = 0;
        while (resolver.TakePending() is { Length: > 0 } batch)
        {
            Assert.InRange(batch.Length, 1, 50);
            count += batch.Length;
            resolver.Complete(batch, batch.ToDictionary(id => id, id => $"T{id}"));
        }
        Assert.Equal(256, count);
        Assert.Equal("T1", resolver.Resolve("1"));
        Assert.Equal("257", resolver.Resolve("257"));
        resolver.Complete(resolver.TakePending(), new Dictionary<int, string> { [257] = "New" });
        Assert.Equal("1", resolver.Resolve("1"));
        Assert.Equal("New", resolver.Resolve("257"));
        Assert.Equal([1], resolver.TakePending());
        Assert.Throws<ArgumentOutOfRangeException>(() => resolver.TakePending(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => resolver.TakePending(51));
    }

    [Fact]
    public void LimitsTitlesWithoutSplittingSurrogatePairs()
    {
        string prefix = new('a', 95);
        Assert.Equal(prefix, LobbyTitleResolver.CleanTitle(prefix + "🚀"));
        Assert.Equal(prefix + "b", LobbyTitleResolver.CleanTitle(prefix + "bc"));
        Assert.Equal(prefix[..94] + "🚀", LobbyTitleResolver.CleanTitle(prefix[..94] + "🚀x"));
    }

    [Fact]
    public async Task InFlightRequestsCountTowardsCapacityButStillAcceptDuplicateReaders()
    {
        var resolver = new LobbyTitleResolver();
        var token = TestContext.Current.CancellationToken;
        var first = resolver.ResolveAsync("1");
        for (int id = 2; id <= 256; id++) resolver.Resolve(id.ToString(CultureInfo.InvariantCulture));
        int[] batch = resolver.TakePending();
        Assert.Equal(Enumerable.Range(1, 50), batch);
        var duplicate = resolver.ResolveAsync("1");
        Assert.False(duplicate.IsCompleted);
        Assert.Null(await resolver.ResolveAsync("257").WaitAsync(token));

        resolver.Complete(batch, new Dictionary<int, string> { [1] = "Scanner" });
        Assert.Equal("Scanner", await first.WaitAsync(token));
        Assert.Equal("Scanner", await duplicate.WaitAsync(token));
        Assert.Equal("257", resolver.Resolve("257"));
        var pending = new List<int>();
        while (resolver.TakePending() is { Length: > 0 } chunk) pending.AddRange(chunk);
        Assert.Equal(Enumerable.Range(51, 207), pending);
    }
}
