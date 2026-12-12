using System.Web;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    private const string EmbeddedFile = """
        {"id":42,"name":"Fixture","name_id":"fixture","modfile":{
            "id":81,"mod_id":42,"filename":"mod.zip","filesize":4}}
        """;

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":[null]}""")]
    [InlineData("""{"data":[{}]}""")]
    [InlineData("""{"data":[{"mod_id":0}]}""")]
    [InlineData("""{"data":[{"mod_id":-2}]}""")]
    [InlineData("""{"result_total":2,"data":[]}""")]
    public async Task IncompleteDependenciesCannotBeAcceptedAsAnEmptyList(string body)
    {
        int calls = 0;
        using var handler = new Handler(_ => Json(++calls switch
        {
            1 => EmbeddedFile,
            2 => body,
            _ => """{"data":[{"mod_id":12}]}"""
        }));
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ModIoException>(() => client.ResolveAsync(42, 81, token));
        var retry = await client.ResolveAsync(42, 81, token);
        Assert.Equal([12L], retry.DependencyIds);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task DependencyPagesDeduplicateAndExcludeSelfAcrossOffsetsWithoutCachingTheList()
    {
        var offsets = new List<string?>();
        using var handler = new Handler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/42", StringComparison.Ordinal)) return Json(EmbeddedFile);
            Assert.EndsWith("/42/dependencies", uri.AbsolutePath);
            var query = HttpUtility.ParseQueryString(uri.Query);
            Assert.Equal("true", query["recursive"]);
            offsets.Add(query["_offset"]);
            return Json(offsets.Count switch
            {
                1 => """{"result_total":5,"data":[{"mod_id":42},{"mod_id":9},{"mod_id":12}]}""",
                2 => """{"result_total":5,"data":[{"mod_id":9},{"mod_id":8}]}""",
                _ => """{"result_total":0,"data":[]}"""
            });
        });
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        var selected = await client.ResolveAsync(42, 81, token);
        Assert.Equal([9L, 12L, 8L], selected.DependencyIds);
        Assert.Empty((await client.ResolveAsync(42, 81, token)).DependencyIds);
        Assert.Equal(["0", "3", "0"], offsets);
    }

    [Fact]
    public async Task TruncatedSecondPageCannotCommitAPartialDependencyList()
    {
        int calls = 0;
        using var handler = new Handler(_ => Json(++calls switch
        {
            1 => EmbeddedFile,
            2 => """{"result_total":3,"data":[{"mod_id":12}]}""",
            _ => """{"result_total":3,"data":[]}"""
        }));
        using var client = new ModIoClient(Credential, null, handler);
        await Assert.ThrowsAsync<ModIoException>(() => client.ResolveAsync(42, 81, TestContext.Current.CancellationToken));
        Assert.Equal(3, calls);
    }
}
