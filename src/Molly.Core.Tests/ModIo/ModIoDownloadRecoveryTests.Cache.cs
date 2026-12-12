using System.Net;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    private static HttpResponseMessage CatalogResponse(string name) =>
        Json($$$"""{"data":[{"id":42,"name":"{{{name}}}","name_id":"fixture"}]}""");

    [Fact]
    public async Task SuccessfulRefreshReplacesBothPageAndModAcrossClients()
    {
        int calls = 0;
        var token = TestContext.Current.CancellationToken;
        using var handler = new Handler(_ => CatalogResponse(++calls == 1 ? "Previous" : "Current"));
        var limits = new ModIoRequestLimiter(new ManualClock());
        using var first = new ModIoClient(Credential, null, handler, limits);
        using var second = new ModIoClient(Credential, null, handler, limits);
        var query = ModIoCatalogQuery.Search("sample");
        Assert.Equal("Previous", Assert.Single((await query.FetchAsync(first, cancellationToken: token)).Mods).Name);

        var fresh = await query.FetchAsync(second, cancellationToken: token, refresh: true);

        Assert.Equal("Current", Assert.Single(fresh.Mods).Name);
        Assert.Equal("Current", (await first.GetModAsync(42, token)).Name);
        Assert.Same(fresh, await query.FetchAsync(first, cancellationToken: token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FailedRefreshLeavesLastSuccessfulPageIntact()
    {
        int calls = 0;
        var token = TestContext.Current.CancellationToken;
        using var handler = new Handler(_ => ++calls == 1
            ? CatalogResponse("Original") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        using var client = new ModIoClient(Credential, null, handler);
        var query = ModIoCatalogQuery.Search("fixture");
        var first = await query.FetchAsync(client, cancellationToken: token);
        await Assert.ThrowsAsync<ModIoException>(() => query.FetchAsync(client, cancellationToken: token, refresh: true));
        Assert.Same(first, await query.FetchAsync(client, cancellationToken: token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task LateResponseCannotOverwriteNewerMetadata()
    {
        var token = TestContext.Current.CancellationToken;
        var cache = new ModIoMetadataCache(new ManualClock());
        var gate = new TaskCompletionSource<ModIoMod>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = SelectedFile().Mod;
        var current = previous with { Name = "Updated" };
        var older = cache.GetAsync("account", ModIoQuery.Mod(previous.Id).Details.Path, _ => gate.Task, token);
        cache.RememberMod("account", current, cache.BeginRead());
        gate.SetResult(previous);
        Assert.Same(previous, await older);
        Assert.Same(current, await ReadCachedMod(cache, previous.Id));
    }

    [Fact]
    public async Task LiveBatchReaderSurvivesCancellationOfTheOriginalRequest()
    {
        var token = TestContext.Current.CancellationToken;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? gate.Task : Task.FromResult(CatalogResponse("Current")));
        using var client = new ModIoClient(Credential, null, handler);
        var lookup = client.CreateBatchLookup([42, 43]);
        var old = lookup(43, owner.Token);
        var live = lookup(42, token);
        owner.Cancel();
        gate.SetCanceled(owner.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => old);
        Assert.Equal("Current", (await live.WaitAsync(TimeSpan.FromSeconds(3), token)).Name);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(29999, 1)]
    [InlineData(30000, 2)]
    [InlineData(30001, 2)]
    public async Task ReusingMetadataDoesNotExtendItsLifetime(int milliseconds, int expectedRequests)
    {
        var clock = new ManualClock();
        int calls = 0;
        using var handler = new Handler(_ => { calls++; return Json(Mod); });
        using var client = new ModIoClient(Credential, null, handler, new(clock));
        var token = TestContext.Current.CancellationToken;
        await client.GetModAsync(42, token);
        clock.Advance(TimeSpan.FromSeconds(20));
        await client.GetModAsync(42, token);
        clock.Advance(TimeSpan.FromMilliseconds(milliseconds - 20000));
        Assert.Equal(42, (await client.GetModAsync(42, token)).Id);
        Assert.Equal(expectedRequests, calls);
    }

    [Fact]
    public async Task CanceledReadCannotUseOrEvictCachedMetadata()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var cache = new ModIoMetadataCache(new ManualClock());
        var mod = SelectedFile().Mod;
        var path = ModIoQuery.Mod(mod.Id).Details.Path;
        cache.RememberMod("account", mod, cache.BeginRead());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cache.GetAsync<ModIoMod>("account", path, _ => throw new InvalidOperationException(), canceled.Token));
        Assert.Same(mod, await ReadCachedMod(cache, mod.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderPageCannotReplaceDetailsFromALaterSearch(bool sameQuery)
    {
        var token = TestContext.Current.CancellationToken;
        var cache = new ModIoMetadataCache(new ManualClock());
        var gate = new TaskCompletionSource<ModIoCatalogPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = SelectedFile().Mod;
        var current = previous with { Name = "Updated" };
        var older = cache.GetAsync("account", "original", _ => gate.Task, token);
        var page = new ModIoCatalogPage([current], null);
        string path = sameQuery ? "original" : "another";
        await cache.GetAsync("account", path, _ => Task.FromResult(page), token, refresh: true);
        gate.SetResult(new([previous], null));

        Assert.Same(previous, Assert.Single((await older).Mods));
        Assert.Same(current, await ReadCachedMod(cache, current.Id));
        Assert.Same(page, await cache.GetAsync<ModIoCatalogPage>("account", path, _ => throw new InvalidOperationException(), token));
    }

    [Fact]
    public async Task ReplacingMetadataAtCapacityProtectsTheRenewedItem()
    {
        var cache = new ModIoMetadataCache(new ManualClock());
        var mod = SelectedFile().Mod;
        for (int id = 1; id <= 256; id++) cache.RememberMod("account", mod with { Id = id }, cache.BeginRead());
        cache.RememberMod("account", mod with { Id = 1, Name = "Renewed" }, cache.BeginRead());
        Assert.Equal(2, (await ReadCachedMod(cache, 2)).Id);
        cache.RememberMod("account", mod with { Id = 257 }, cache.BeginRead());

        Assert.Equal("Renewed", (await ReadCachedMod(cache, 1)).Name);
        Assert.Equal(257, (await ReadCachedMod(cache, 257)).Id);
        Assert.Equal("Miss", (await ReadCachedMod(cache, 2)).Name);
    }

    [Fact]
    public async Task LongDescriptionsEvictOnlyEnoughItemsToStayWithinBudget()
    {
        var cache = new ModIoMetadataCache(new ManualClock());
        var mod = SelectedFile().Mod with { Description = new string('x', 1536 * 1024) };
        for (int id = 1; id <= 3; id++) cache.RememberMod("account", mod with { Id = id }, cache.BeginRead());

        Assert.Equal(2, (await ReadCachedMod(cache, 2)).Id);
        Assert.Equal(3, (await ReadCachedMod(cache, 3)).Id);
        Assert.Equal("Miss", (await ReadCachedMod(cache, 1)).Name);
    }

    [Fact]
    public async Task UncacheableReplacementInvalidatesPreviousDetailsButLeavesOtherModsAlone()
    {
        var cache = new ModIoMetadataCache(new ManualClock());
        var mod = SelectedFile().Mod;
        cache.RememberMod("account", mod, cache.BeginRead());
        cache.RememberMod("account", mod with { Id = 43 }, cache.BeginRead());
        cache.RememberMod("account", mod with { Description = new string('x', 2 * 1024 * 1024) }, cache.BeginRead());

        Assert.Equal("Miss", (await ReadCachedMod(cache, 42)).Name);
        Assert.Equal(43, (await ReadCachedMod(cache, 43)).Id);
    }

    private static Task<ModIoMod> ReadCachedMod(ModIoMetadataCache cache, long id) =>
        cache.GetAsync("account", ModIoQuery.Mod(id).Details.Path,
            _ => Task.FromResult(SelectedFile().Mod with { Name = "Miss", Id = -1 }), TestContext.Current.CancellationToken);

    [Fact]
    public async Task SimultaneousRefreshesShareOneFreshReadAcrossClients()
    {
        int calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.Current.CancellationToken;
        using var handler = new Handler(async _ =>
        {
            if (++calls == 1) return CatalogResponse("Original");
            await gate.Task.WaitAsync(token);
            return CatalogResponse("Refreshed");
        });
        var limits = new ModIoRequestLimiter(new ManualClock());
        using var first = new ModIoClient(Credential, null, handler, limits);
        using var second = new ModIoClient(Credential, null, handler, limits);
        var query = ModIoCatalogQuery.Search("sample");
        await query.FetchAsync(first, cancellationToken: token);
        var owner = query.FetchAsync(first, cancellationToken: token, refresh: true);
        var reader = query.FetchAsync(second, cancellationToken: token, refresh: true);
        gate.SetResult();
        var results = await Task.WhenAll(owner, reader).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Equal(2, calls);
        Assert.All(results, page => Assert.Equal("Refreshed", Assert.Single(page.Mods).Name));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    public async Task InvalidPageCannotReplaceSuccessfulCatalogOrFileList(string body)
    {
        int calls = 0;
        var token = TestContext.Current.CancellationToken;
        using var handler = new Handler(_ => ++calls switch
        {
            1 => CatalogResponse("Original"),
            2 or 3 => Json(body),
            _ => Json("""{"data":[{"id":81,"mod_id":42,"filename":"test.zip"}]}""")
        });
        using var client = new ModIoClient(Credential, null, handler);
        var query = ModIoCatalogQuery.Search("sample");
        var page = await query.FetchAsync(client, cancellationToken: token);
        await Assert.ThrowsAsync<ModIoException>(() => query.FetchAsync(client, cancellationToken: token, refresh: true));
        Assert.Same(page, await query.FetchAsync(client, cancellationToken: token));
        await Assert.ThrowsAsync<ModIoException>(() => client.GetFilesAsync(42, token));
        Assert.Equal(81, Assert.Single(await client.GetFilesAsync(42, token)).Id);
        Assert.Equal(4, calls);
    }
}
