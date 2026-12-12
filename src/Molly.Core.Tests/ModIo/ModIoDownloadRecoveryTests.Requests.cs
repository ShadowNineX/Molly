using System.Net;
using System.Net.Http.Headers;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    private const string Mod = """{"id":42,"name":"Fixture","name_id":"fixture","modfile":{"id":82}}""";

    [Fact]
    public async Task FactoryUsesCurrentCredentialsAndKeepsCatalogFiltersSeparate()
    {
        var saved = new Dictionary<ModIoCredentialKind, ModIoCredential>();
        var calls = new List<string?>();
        const string search = "A&B + 雪?x=3#tag";
        var handler = new Handler(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.Equal(search, query["_q"]);
            Assert.Equal("50", query["_offset"]);
            Assert.Equal("50", query["_limit"]);
            Assert.Equal("-date_updated", query["_sort"]);
            Assert.Equal("Verified", query["tags-in"]);
            calls.Add(request.Headers.Authorization?.Scheme ?? query["api_key"]);
            return Json("""{"data":[]}""");
        });
        using var factory = new ModIoClientFactory(kind => Task.FromResult(saved.GetValueOrDefault(kind)),
            handler, new ManualClock());
        var token = TestContext.Current.CancellationToken;
        Task Browse(ModIoClient client) => client.BrowseAsync(search, ModIoCatalogSort.RecentlyUpdated,
            ModIoApprovalCategory.Verified, 50, token);

        Assert.Null(await factory.TryOpenAsync());
        saved.Add(ModIoCredentialKind.OAuthToken, new(ModIoCredentialKind.OAuthToken, "test-oauth"));
        using (var oauth = await factory.TryOpenAsync()) await Browse(Assert.IsType<ModIoClient>(oauth));
        saved.Add(ModIoCredentialKind.ApiKey, Credential);
        using (var key = await factory.TryOpenAsync()) await Browse(Assert.IsType<ModIoClient>(key));
        using (var same = await factory.TryOpenAsync()) await Browse(Assert.IsType<ModIoClient>(same));
        using (var candidate = factory.OpenWithApiKey("new-fixture")) await Browse(candidate);
        saved.Clear();
        Assert.Null(await factory.TryOpenAsync());
        Assert.Equal(["Bearer", "test-fixture", "new-fixture"], calls);
    }

    [Fact]
    public async Task OnlySavedCredentialsUseOAuthFallbackAndTheCdnReceivesNeitherCredential()
    {
        var token = TestContext.Current.CancellationToken;
        using var files = new TestArchives();
        string destination = Path.Combine(files.Path, "test.zip");
        var calls = new List<string?>();
        var handler = new Handler(request =>
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            calls.Add(request.Headers.Authorization?.Scheme ?? query["api_key"]);
            if (request.RequestUri.Host == "files.modcdn.io")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(GoodDownload) };
            return request.Headers.Authorization is null ? new HttpResponseMessage(HttpStatusCode.Forbidden) : FileMetadata();
        });
        using var factory = new ModIoClientFactory(kind => Task.FromResult<ModIoCredential?>(
            kind == ModIoCredentialKind.ApiKey ? Credential : new(kind, "test-oauth")), handler, new ManualClock());
        using var candidate = factory.OpenWithApiKey("new-fixture");
        await Assert.ThrowsAsync<ModIoException>(() => candidate.DownloadAsync(SelectedFile(), destination, token));
        using var saved = Assert.IsType<ModIoClient>(await factory.TryOpenAsync());
        await saved.DownloadAsync(SelectedFile(), destination, token);
        Assert.Equal(["new-fixture", "test-fixture", "Bearer", null], calls);
        Assert.Equal(GoodDownload, await File.ReadAllBytesAsync(destination, token));
    }

    [Fact]
    public async Task EndpointLimitBlocksEveryIdOnThatRouteButNotOtherRoutes()
    {
        var clock = new ManualClock();
        int calls = 0;
        using var handler = new Handler(request =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                var response = Json("""{"error":{"code":429,"error_ref":11009}}""");
                response.StatusCode = HttpStatusCode.TooManyRequests;
                response.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(8));
                return response;
            }
            return request.RequestUri!.AbsolutePath.EndsWith("/42", StringComparison.Ordinal)
                ? Json(Mod) : Json("""{"data":[]}""");
        });
        var token = TestContext.Current.CancellationToken;
        var limiter = new ModIoRequestLimiter(clock);
        using var client = new ModIoClient(Credential, null, handler, limiter);
        var pending = client.GetModAsync(42, token);
        var otherId = ModIoRequestLimiter.Endpoint(new Uri("https://api.mod.io/v1/games/2475/mods/89"));
        Assert.False(limiter.TryStart(otherId, false, out var remaining));
        Assert.Equal(TimeSpan.FromSeconds(8), remaining);
        await client.SearchAsync("fixture", token).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Equal(2, calls);
        Assert.False(pending.IsCompleted);
        clock.Advance(remaining);
        Assert.Equal(42, (await pending.WaitAsync(TimeSpan.FromSeconds(3), token)).Id);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("""{"error":{"error_ref":11008}}""")]
    [InlineData("invalid error body")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"error":null}""")]
    [InlineData("""{"error":{"error_ref":"11009"}}""")]
    [InlineData("""{"error":{"error_ref":99999999999999}}""")]
    [InlineData("""{"error":{"error_ref":"unrecognized"}}""")]
    public async Task GlobalOrUnknownLimitsPauseOtherRoutesEvenWhenCanceled(string body)
    {
        var clock = new ManualClock();
        var limiter = new ModIoRequestLimiter(clock);
        using var response = Json(body);
        response.StatusCode = HttpStatusCode.TooManyRequests;
        await limiter.PauseAsync(ModIoEndpoint.Mod, response, TestContext.Current.CancellationToken);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await limiter.PauseAsync(ModIoEndpoint.Files, response, canceled.Token);
        Assert.False(limiter.TryStart(ModIoEndpoint.Mods, true, out var wait));
        Assert.Equal(TimeSpan.FromMinutes(1), wait);
    }

    [Fact]
    public async Task LargeUpdateReviewFetchesOnlyOnePagePerFiftyUniqueMods()
    {
        var token = TestContext.Current.CancellationToken;
        int calls = 0;
        using var handler = new Handler(request =>
        {
            calls++;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            var ids = query["id-in"]!.Split(',');
            Assert.Equal(50, ids.Length);
            Assert.Equal("50", query["_limit"]);
            var rows = ids.Reverse().Where(id => id != "3").Select(id =>
                $$$"""{"id":{{{id}}},"name":"Test","name_id":"test","modfile":{"id":10}}""");
            return Json("{\"data\":[" + string.Join(',', rows) + "]}");
        });
        using var client = new ModIoClient(Credential, null, handler);
        var mods = Enumerable.Range(1, 100).Select(id =>
            new ProfileMod(Guid.NewGuid(), "Fixture", "test.zip", ModIoId: id, ModIoFileId: 5)).ToList();
        mods.Add(mods[0] with { Id = Guid.NewGuid() });
        var profile = new ModProfile("Fixture", null, mods);
        var result = await profile.CheckForUpdatesAsync(client, token);

        Assert.Equal(2, calls);
        Assert.Equal(3, Assert.Single(result.Issues).Mod.ModIoId);
        Assert.Equal(mods.Where(mod => mod.ModIoId != 3), result.Updates.Select(update => update.Mod));
    }

    [Fact]
    public async Task FreshChecksIgnoreDisplayCacheAndDoNotRetryEachMissingMod()
    {
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? Json(Mod) : Json("""{"data":[]}"""));
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        await client.GetModAsync(42, token);
        var lookup = client.CreateBatchLookup([42, 43]);
        foreach (long id in new long[] { 42, 43 })
        {
            var error = await Assert.ThrowsAsync<ModIoException>(() => lookup(id, token));
            Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        }
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CatalogSeedsDetailsAcrossClientsButNeverAcrossCredentialsOrIndefinitely()
    {
        var clock = new ManualClock();
        var limits = new ModIoRequestLimiter(clock);
        var token = TestContext.Current.CancellationToken;
        int calls = 0;
        using var handler = new Handler(request =>
        {
            calls++;
            return request.RequestUri!.AbsolutePath.EndsWith("/42", StringComparison.Ordinal)
                ? Json(Mod) : Json("{\"data\":[" + Mod + "]}");
        });
        using var first = new ModIoClient(Credential, null, handler, limits);
        using var second = new ModIoClient(Credential, null, handler, limits);
        using var different = new ModIoClient(new(ModIoCredentialKind.ApiKey, "unrelated-fixture"), null, handler, limits);
        await first.SearchAsync("  test ", token);
        await second.SearchAsync("test", token);
        await second.GetModAsync(42, token);
        Assert.Equal(1, calls);
        await different.GetModAsync(42, token);
        Assert.Equal(2, calls);
        clock.Advance(TimeSpan.FromSeconds(30));
        await second.GetModAsync(42, token);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task CachedCatalogSelectionSkipsRedundantLookupsButChecksDependenciesAndFreshDownload()
    {
        var token = TestContext.Current.CancellationToken;
        using var files = new TestArchives();
        var requests = new List<string>();
        using var handler = new Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add(path);
            return path switch
            {
                "/v1/games/2475/mods" => Json("""
                    {"data":[{"id":42,"name":"Fixture","name_id":"fixture","modfile":{
                        "id":81,"mod_id":42,"filename":"mod.zip","filesize":4,
                        "download":{"binary_url":"https://files.modcdn.io/stale"}}}]}
                    """),
                "/v1/games/2475/mods/42/dependencies" => Json("""{"data":[{"mod_id":50}]}"""),
                "/v1/games/2475/mods/42/files/81" => FileMetadata(),
                "/test-mod" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(GoodDownload) },
                _ => throw new InvalidOperationException("Unexpected API call.")
            };
        });
        using var client = new ModIoClient(Credential, null, handler);
        await client.SearchAsync("fixture", token);
        var selected = await client.ResolveAsync(42, cancellationToken: token);
        Assert.Equal([50L], selected.DependencyIds);
        Assert.Equal(2, requests.Count);
        await client.DownloadAsync(selected, Path.Combine(files.Path, "test.zip"), token);
        Assert.Equal(4, requests.Count);
        Assert.Equal("/test-mod", requests[^1]);
    }

    [Fact]
    public async Task AFailedLookupDoesNotPoisonTheNextRequest()
    {
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : Json(Mod));
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ModIoException>(() => client.GetModAsync(42, token));
        Assert.Equal(42, (await client.GetModAsync(42, token)).Id);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ConcurrentReadersShareOneRequestAndCanCancelIndependently()
    {
        var token = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var handler = new Handler(async _ =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task.WaitAsync(token);
            return Json(Mod);
        });
        using var client = new ModIoClient(Credential, null, handler);
        var first = client.GetModAsync(42, token);
        var second = client.GetModAsync(42, cancel.Token);
        var third = client.GetModAsync(42, token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        gate.SetResult();
        await Task.WhenAll(first, third).WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Equal(1, calls);
    }
}
