using System.Net;
using System.Text.Json;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed partial class ModIoDownloadRecoveryTests
{
    private const string DownloadRoute = "/v1/games/2475/mods/42/files/81/download";
    private const string Binary = "https://files.modcdn.io/test-mod";

    [Fact]
    public void ApiTransportsHaveIndependentPoolsAndRequireExplicitRedirects()
    {
        using var first = ApiTransport.CreateHandler();
        using var second = ApiTransport.CreateHandler();
        Assert.NotSame(first, second);
        Assert.False(first.AllowAutoRedirect);
        Assert.False(first.UseCookies);
        Assert.Equal(TimeSpan.FromMinutes(5), first.PooledConnectionLifetime);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RelativeRedirectsKeepTheOriginalHostAndNeverForwardApiKeys(int status)
    {
        int calls = 0;
        using var files = new TestArchives();
        string destination = Path.Combine(files.Path, "test.zip");
        using var handler = new Handler(request =>
        {
            if (++calls == 1) return FileMetadata();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal(calls == 2 ? Binary : "https://files.modcdn.io/resolved?part=1", request.RequestUri!.AbsoluteUri);
            return calls == 2 ? Redirect("/resolved?part=1", status) : BinaryResponse();
        });
        using var client = new ModIoClient(Credential, null, handler);
        var token = TestContext.Current.CancellationToken;
        await client.DownloadAsync(SelectedFile(), destination, token);
        Assert.Equal(3, calls);
        Assert.Equal(GoodDownload, await File.ReadAllBytesAsync(destination, token));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(files.Path)));
    }

    [Theory]
    [InlineData("https://api.mod.io" + DownloadRoute, true)]
    [InlineData("https://g-2475.modapi.io" + DownloadRoute + "/test.zip?part=1", true)]
    [InlineData("https://api.mod.io" + DownloadRoute + "-other", false)]
    [InlineData("https://api.mod.io/v1/games/2475/mods/43/files/81/download", false)]
    [InlineData("https://api.mod.io/v1/games/2475/mods/42/files/82/download", false)]
    [InlineData("https://files.modcdn.io" + DownloadRoute, false)]
    [InlineData("https://assets.mod.io" + DownloadRoute, false)]
    public async Task OAuthIsRestrictedToTheSelectedFileOnItsApiHost(string uri, bool allowAuthorization)
    {
        using var files = new TestArchives();
        int calls = 0;
        using var handler = new Handler(request =>
        {
            if (++calls == 1) return DownloadMetadata(uri);
            if (calls == 2)
            {
                Assert.Equal(uri, request.RequestUri!.AbsoluteUri);
                Assert.Equal(allowAuthorization ? "Bearer" : null, request.Headers.Authorization?.Scheme);
                return Redirect(Binary);
            }
            Assert.Equal(Binary, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return BinaryResponse();
        });
        using var client = new ModIoClient(new(ModIoCredentialKind.OAuthToken, "test-fixture"), null, handler);
        await client.DownloadAsync(SelectedFile(), Path.Combine(files.Path, "test.zip"), TestContext.Current.CancellationToken);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://files.modcdn.io.invalid/file")]
    [InlineData("https://othermodcdn.io/file")]
    [InlineData("https://files.modcdn.io:8443/file")]
    [InlineData("https://user@files.modcdn.io/file")]
    [InlineData("//unrelated.invalid/archive")]
    [InlineData("https://g-1.modapi.io/file")]
    public async Task UnsafeOrMissingRedirectStopsBeforeTheNextRequest(string? target)
    {
        await AssertRedirectRejected(target);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("ftp")]
    public async Task DownloadRejectsProtocolChangesOnTheSameCdnHost(string scheme)
    {
        var alternate = new UriBuilder(Binary) { Scheme = scheme, Port = -1 };
        await AssertRedirectRejected(alternate.Uri.AbsoluteUri);
    }

    private static async Task AssertRedirectRejected(string? target)
    {
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? FileMetadata() : Redirect(target));
        await AssertArchivePreserved(handler);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task RedirectChainHasAFiniteLimit(int hops, bool success)
    {
        int calls = 0;
        using var handler = new Handler(_ =>
        {
            if (++calls == 1) return FileMetadata();
            return calls <= hops + 1 ? Redirect("/hop" + calls) : BinaryResponse();
        });
        if (success)
        {
            using var files = new TestArchives();
            using var client = new ModIoClient(Credential, null, handler);
            var token = TestContext.Current.CancellationToken;
            var destination = Path.Combine(files.Path, "test.zip");
            await client.DownloadAsync(SelectedFile(), destination, token);
            Assert.Equal(GoodDownload, await File.ReadAllBytesAsync(destination, token));
        }
        else await AssertArchivePreserved(handler);
        Assert.Equal(7, calls);
    }

    [Theory]
    [InlineData("""{"id":82,"mod_id":42,"download":{"binary_url":"https://files.modcdn.io/test"}}""")]
    [InlineData("""{"id":81,"mod_id":43,"download":{"binary_url":"https://files.modcdn.io/test"}}""")]
    [InlineData("""{"id":81,"mod_id":42,"platforms":[{"platform":"linux","status":1}],"download":{"binary_url":"https://files.modcdn.io/test"}}""")]
    [InlineData("""{"id":81,"mod_id":42,"platforms":[{"platform":"windows","status":0},{"platform":"all","status":1}],"download":{"binary_url":"https://files.modcdn.io/test"}}""")]
    [InlineData("""{"id":81,"mod_id":42,"download":null}""")]
    [InlineData("""{"id":81,"mod_id":42,"download":{"binary_url":"relative.zip"}}""")]
    [InlineData("""{"id":81,"mod_id":42,"download":{"binary_url":"https://unrelated.invalid/file"}}""")]
    public async Task InvalidFileMetadataCannotReplaceACachedArchive(string metadata)
    {
        int calls = 0;
        using var handler = new Handler(_ => { calls++; return Json(metadata); });
        await AssertArchivePreserved(handler);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0000000000000000000000000000000G")]
    [InlineData("000000000000000000000000000000000")]
    public async Task MalformedChecksumStopsBeforeDownloadingAnyBytes(string checksum)
    {
        int calls = 0;
        using var handler = new Handler(_ => ++calls == 1 ? DownloadMetadata(Binary, checksum) : BinaryResponse());
        await AssertArchivePreserved(handler);
        Assert.Equal(1, calls);
    }

    private static async Task AssertArchivePreserved(Handler handler)
    {
        using var files = new TestArchives();
        var token = TestContext.Current.CancellationToken;
        var destination = Path.Combine(files.Path, "existing.zip");
        byte[] previous = [2, 4, 6];
        await File.WriteAllBytesAsync(destination, previous, token);
        using var client = new ModIoClient(Credential, null, handler);
        await Assert.ThrowsAsync<ModIoException>(() => client.DownloadArchiveAsync(SelectedFile(), destination, token));
        Assert.Equal(previous, await File.ReadAllBytesAsync(destination, token));
        Assert.Equal(destination, Assert.Single(Directory.GetFiles(files.Path)));
    }

    private static HttpResponseMessage DownloadMetadata(string url, string? checksum = null) =>
        Json(JsonSerializer.Serialize(new
        {
            id = 81, mod_id = 42, filename = "mod.zip", filesize = GoodDownload.Length,
            filehash = new { md5 = checksum }, download = new { binary_url = url }
        }));

    private static HttpResponseMessage Redirect(string? target, int status = 302) => new((HttpStatusCode)status)
    {
        Headers = { Location = target is null ? null : new Uri(target, UriKind.RelativeOrAbsolute) }
    };

    private static HttpResponseMessage BinaryResponse() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(GoodDownload) };
}
