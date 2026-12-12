using System.Net;
using System.Net.Http.Headers;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    [Theory]
    [InlineData("api.mod.io/v1/games/2475/mods?_limit=50", "Mods")]
    [InlineData("api.mod.io/v1/games/2475/mods/42/", "Mod")]
    [InlineData("g-2475.modapi.io/v1/games/2475/mods/999/dependencies", "Dependencies")]
    [InlineData("api.mod.io/v1/games/2475/mods/42/files", "Files")]
    [InlineData("api.mod.io/v1/games/2475/mods/42/files/81", "File")]
    [InlineData("api.mod.io/v1/games/2475/mods/42/files/81/download", "Download")]
    [InlineData("g-2475.modapi.io/v1/games/2475/mods/3/files/4/download/mod.zip", "Download")]
    [InlineData("api.mod.io/v1/games/2475", "OtherApi")]
    [InlineData("assets.modcdn.io/v1/games/2475/mods/42", "Media")]
    public void RateLimitRouteIgnoresIdsAndQueryParameters(string route, string expected)
    {
        Assert.Equal(expected, ModIoRequestLimiter.Endpoint(new Uri("https://" + route)).ToString());
    }

    [Theory]
    [InlineData(false, 1000)]
    [InlineData(true, 500)]
    public void BurstRefillsAtTheExactBoundaryAndPollingDoesNotSpendBudget(bool oauth, int refillMs)
    {
        var clock = new ManualClock();
        var limiter = new ModIoRequestLimiter(clock);
        for (int i = 0; i < 6; i++)
            Assert.True(limiter.TryStart(ModIoEndpoint.Mod, oauth, out _));

        for (int i = 0; i < 50; i++)
        {
            Assert.False(limiter.TryStart(ModIoEndpoint.Files, oauth, out var remaining));
            Assert.Equal(TimeSpan.FromMilliseconds(refillMs), remaining);
        }
        clock.Advance(TimeSpan.FromMilliseconds(refillMs - 1));
        Assert.False(limiter.TryStart(ModIoEndpoint.Dependencies, oauth, out var last));
        Assert.Equal(TimeSpan.FromMilliseconds(1), last);
        clock.Advance(last);
        Assert.True(limiter.TryStart(ModIoEndpoint.Files, oauth, out var wait));
        Assert.Equal(TimeSpan.Zero, wait);
        Assert.False(limiter.TryStart(ModIoEndpoint.Mod, oauth, out var next));
        Assert.Equal(TimeSpan.FromMilliseconds(refillMs), next);
    }

    [Theory]
    [InlineData(-5, 60)]
    [InlineData(0, 60)]
    [InlineData(1, 1)]
    [InlineData(120, 120)]
    public async Task AbsoluteRetryDatesUseTheServerDelayOrFallbackWindow(int offset, int expected)
    {
        var clock = new ManualClock();
        var limiter = new ModIoRequestLimiter(clock);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(offset));
        await limiter.PauseAsync(ModIoEndpoint.Files, response, TestContext.Current.CancellationToken);

        Assert.False(limiter.TryStart(ModIoEndpoint.Mods, false, out var remaining));
        Assert.Equal(TimeSpan.FromSeconds(expected), remaining);
        clock.Advance(remaining);
        Assert.True(limiter.TryStart(ModIoEndpoint.Mods, false, out _));
    }

    [Fact]
    public async Task LongestApplicableCooldownWinsWithoutSpendingApiBudget()
    {
        var clock = new ManualClock();
        var limiter = new ModIoRequestLimiter(clock);
        await Pause(20, scoped: true);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Pause(3, scoped: true);
        await Pause(10, scoped: false);
        Assert.False(limiter.TryStart(ModIoEndpoint.File, true, out var global));
        Assert.Equal(TimeSpan.FromSeconds(10), global);
        Assert.False(limiter.TryStart(ModIoEndpoint.Mod, false, out var scoped));
        Assert.Equal(TimeSpan.FromSeconds(15), scoped);
        await Pause(30, scoped: false);
        Assert.False(limiter.TryStart(ModIoEndpoint.Mod, false, out var extended));
        Assert.Equal(TimeSpan.FromSeconds(30), extended);
        clock.Advance(extended);
        for (int i = 0; i < 6; i++)
            Assert.True(limiter.TryStart(ModIoEndpoint.Mod, false, out _));

        async Task Pause(int seconds, bool scoped)
        {
            using var response = Json(scoped ? """{"error":{"error_ref":11009}}""" : "{}");
            response.StatusCode = HttpStatusCode.TooManyRequests;
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            await limiter.PauseAsync(ModIoEndpoint.Mod, response, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ThrottledArtworkDoesNotBlockMetadataOrConsumeAnApiSlot()
    {
        var clock = new ManualClock();
        var limiter = new ModIoRequestLimiter(clock);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StalledContent() };
        await limiter.PauseAsync(ModIoEndpoint.Media, response, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(limiter.TryStart(ModIoEndpoint.Media, false, out var pause));
        Assert.Equal(TimeSpan.FromMinutes(1), pause);
        for (int i = 0; i < 6; i++)
            Assert.True(limiter.TryStart(ModIoEndpoint.Mod, false, out _));
        clock.Advance(pause);
        Assert.True(limiter.TryStart(ModIoEndpoint.Media, false, out _));
    }

    [Theory]
    [InlineData(8192, true)]
    [InlineData(8193, false)]
    public async Task EndpointLimitBodyHasABoundedRead(int bytes, bool scoped)
    {
        var limiter = new ModIoRequestLimiter(new ManualClock());
        using var response = Json("""{"error":{"error_ref":11009}}""".PadRight(bytes));
        response.StatusCode = HttpStatusCode.TooManyRequests;
        await limiter.PauseAsync(ModIoEndpoint.File, response, TestContext.Current.CancellationToken);
        Assert.False(limiter.TryStart(ModIoEndpoint.File, false, out _));
        Assert.Equal(scoped, limiter.TryStart(ModIoEndpoint.Mods, false, out _));
    }

    [Fact]
    public async Task StalledErrorBodyTimesOutAndStillPausesTheQueue()
    {
        var clock = new ManualClock();
        var limiter = new ModIoRequestLimiter(clock);
        using var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StalledContent() };
        var token = TestContext.Current.CancellationToken;
        var pending = limiter.PauseAsync(ModIoEndpoint.Mod, response, token);
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.False(pending.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        await pending.WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.False(limiter.TryStart(ModIoEndpoint.Files, true, out var delay));
        Assert.Equal(TimeSpan.FromMinutes(1), delay);
    }
}
