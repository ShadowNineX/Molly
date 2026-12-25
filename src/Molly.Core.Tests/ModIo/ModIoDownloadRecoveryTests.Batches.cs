using System.Globalization;
using System.Net;
using System.Web;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(49)]
    [InlineData(50)]
    [InlineData(51)]
    [InlineData(99)]
    [InlineData(100)]
    [InlineData(101)]
    public async Task BatchLookupUsesEachUniqueIdOnceAndMatchesOutOfOrderResults(int count)
    {
        var ids = Enumerable.Range(0, count).Select(i => long.MaxValue - i).ToArray();
        var requested = new List<long>();
        int calls = 0;
        using var handler = new Handler(request =>
        {
            var uri = request.RequestUri!;
            var query = HttpUtility.ParseQueryString(uri.Query);
            var expected = ids.Skip(50 * calls++).Take(50).ToArray();
            if (expected.Length == 1)
            {
                Assert.EndsWith("/" + expected[0].ToString(CultureInfo.InvariantCulture), uri.AbsolutePath);
                Assert.Null(query["id-in"]);
                requested.Add(expected[0]);
                return Json(Row(expected[0]));
            }

            var batch = query["id-in"]!.Split(',').Select(id => long.Parse(id, CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal(expected, batch);
            Assert.Equal(expected.Length.ToString(CultureInfo.InvariantCulture), query["_limit"]);
            requested.AddRange(batch);
            return Json("{\"data\":[" + string.Join(',', batch.Reverse().Select(Row)) + "]}");
        });
        using var client = new ModIoClient(Credential, null, handler);
        var lookup = client.CreateBatchLookup(ids.SelectMany(id => new[] { id, id }));
        Assert.Empty(requested);

        foreach (var id in ids.Concat(ids.Reverse()))
            Assert.Equal(id, (await lookup(id, TestContext.Current.CancellationToken)).Id);

        Assert.Equal(ids, requested);
        Assert.Equal((count + 49) / 50, calls);

        static string Row(long id) => $$$"""{"id":{{{id}}},"name":"Test","name_id":"fixture"}""";
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    public void InvalidIdInLaterBatchIsRejectedBeforeAnyNetworkAccess(long invalid)
    {
        using var handler = new Handler(_ => Json(Mod));
        using var client = new ModIoClient(Credential, null, handler);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            client.CreateBatchLookup(Enumerable.Range(1, 50).Select(i => (long)i).Append(invalid)));
    }

    [Fact]
    public async Task BatchChecksIncludeMatchesOnLaterPages()
    {
        var offsets = new List<string?>();
        using var handler = new Handler(request =>
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Assert.Equal("42,43", query["id-in"]);
            offsets.Add(query["_offset"]);
            return Json(offsets.Count switch
            {
                1 => """{"result_limit":1,"result_total":2,"data":[{"id":43,"name":"B","name_id":"b"}]}""",
                2 => """{"result_offset":1,"result_total":2,"data":[{"id":42,"name":"A","name_id":"a"}]}""",
                _ => throw new InvalidOperationException("Unexpected extra page.")
            });
        });
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        var lookup = client.CreateBatchLookup([42, 43]);

        Assert.Equal("A", (await lookup(42, token)).Name);
        Assert.Equal("B", (await lookup(43, token)).Name);
        Assert.Equal("A", (await client.GetModAsync(42, token)).Name);
        Assert.Equal(["0", "1"], offsets);
    }

    [Fact]
    public async Task IncompleteBatchDoesNotCacheTheFirstPage()
    {
        int calls = 0;
        using var handler = new Handler(_ => Json(++calls switch
        {
            1 => """{"result_total":2,"data":[{"id":42,"name":"Partial","name_id":"a"}]}""",
            2 => """{"result_total":2,"data":[]}""",
            _ => Mod
        }));
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        var lookup = client.CreateBatchLookup([42, 43]);

        await Assert.ThrowsAsync<ModIoException>(() => lookup(42, token));
        Assert.Equal("Fixture", (await client.GetModAsync(42, token)).Name);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task BatchRequestsOnlyThePageContainingTheSelectedMod()
    {
        int calls = 0;
        using var handler = new Handler(request =>
        {
            calls++;
            Assert.EndsWith("/42", request.RequestUri!.AbsolutePath);
            return Json(Mod);
        });
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        var lookup = client.CreateBatchLookup(Enumerable.Range(100, 100).Select(i => (long)i).Append(42));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => lookup(41, token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.CreateBatchLookup([])(42, token));
        Assert.Equal(42, (await lookup(42, token)).Id);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"result_total":3,"data":[{"id":42,"name":"A","name_id":"a"}]}""")]
    [InlineData("""{"data":[{"id":42,"name":"A","name_id":"a"},{"id":42,"name":"B","name_id":"b"}]}""")]
    public async Task InvalidBatchFailsOnceWithoutCachingPartialResults(string body)
    {
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? Json(body) : Json(Mod));
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        var lookup = client.CreateBatchLookup([42, 43]);
        await Assert.ThrowsAsync<ModIoException>(() => lookup(42, token));
        await Assert.ThrowsAsync<ModIoException>(() => lookup(43, token));
        Assert.Equal(1, calls);
        Assert.Equal("Fixture", (await client.GetModAsync(42, token)).Name);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task BatchIgnoresInvalidAndUnrequestedRowsAndSharesOnlyValidMatches()
    {
        var token = TestContext.Current.CancellationToken;
        var limits = new ModIoRequestLimiter(new ManualClock());
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? Json("""
            {"data":[null,{"id":42,"name":"A","name_id":"a"},{"id":43,"name":"B","name_id":"!"},
            {"id":44,"name":"Unrequested","name_id":"c"}]}
            """) : Json("""{"id":44,"name":"Direct","name_id":"c"}"""));
        using var client = new ModIoClient(Credential, null, handler, limits);
        using var other = new ModIoClient(Credential, null, handler, limits);
        var lookup = client.CreateBatchLookup([42, 43]);

        var failure = await Assert.ThrowsAsync<ModIoException>(() => lookup(43, token));
        Assert.Equal(HttpStatusCode.NotFound, failure.StatusCode);
        Assert.Equal("A", (await lookup(42, token)).Name);
        Assert.Equal("A", (await other.GetModAsync(42, token)).Name);
        Assert.Equal("Direct", (await other.GetModAsync(44, token)).Name);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancelingOneBatchWaiterDoesNotCreateAnotherRequest()
    {
        int calls = 0;
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new Handler(_ => { calls++; return gate.Task; });
        using var client = new ModIoClient(Credential, null, handler);
        var lookup = client.CreateBatchLookup([42, 43]);
        var token = TestContext.Current.CancellationToken;
        using var reader = CancellationTokenSource.CreateLinkedTokenSource(token);
        var owner = lookup(42, token);
        var waiter = lookup(43, reader.Token);
        reader.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        gate.SetResult(CatalogResponse("Current"));
        Assert.Equal("Current", (await owner).Name);
        Assert.Equal(1, calls);
    }
}
