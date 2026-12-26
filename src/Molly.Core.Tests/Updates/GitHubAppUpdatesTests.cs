using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Molly.Core.Updates;

namespace Molly.Core.Tests.Updates;

public sealed class GitHubAppUpdatesTests
{
    private const string Api = "https://api.github.com/repos/ShadowNineX/Molly/releases/latest";
    private const string Asset = "https://github.com/ShadowNineX/Molly/releases/download/v1.2.3/Molly-win-x64.exe";
    private static readonly byte[] Package = "fixture package"u8.ToArray();
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Package));

    [Theory]
    [InlineData(40)]
    [InlineData(64)]
    public async Task ChangelogUsesTheFullBuildCommitAndReadsOnlyThatSnapshot(int length)
    {
        string commit = new('a', length);
        int requests = 0;
        using var http = Client(request =>
        {
            requests++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"https://raw.githubusercontent.com/ShadowNineX/Molly/{commit}/CHANGELOG.md", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("## [1.1.2]\n- Future\n## [1.1.1]\n- Remote change\n## [1.1.0]\n- Older change")
            };
        });

        var notes = await new GitHubAppUpdates(http).GetWhatsNewAsync(new Version(1, 1, 1, 0), $"1.1.1+{commit}",
            TestContext.Current.CancellationToken);

        Assert.NotNull(notes);
        Assert.Equal("Remote change", Assert.Single(Assert.Single(notes.VisibleReleases(false)).Changes));
        Assert.Equal("Older change", Assert.Single(notes.VisibleReleases(true)[1].Changes));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1.1.1")]
    [InlineData("1.1.1+main")]
    [InlineData("1.1.1+ce522389")]
    [InlineData("1.1.1+aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/")]
    public async Task MissingOrInvalidCommitReadsLocalChangelogWithoutNetwork(string? informationalVersion)
    {
        int requests = 0;
        using var http = Client(_ => { requests++; return new HttpResponseMessage(HttpStatusCode.NotFound); });
        var notes = await new GitHubAppUpdates(http).GetWhatsNewAsync(new Version(1, 1, 1), informationalVersion,
            TestContext.Current.CancellationToken);
        Assert.NotNull(notes);
        Assert.Equal("1.1.1", Assert.Single(notes.VisibleReleases(false)).VersionNumber);
        Assert.Equal(0, requests);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("missing")]
    [InlineData("timeout")]
    [InlineData("wrong-version")]
    [InlineData("oversized")]
    [InlineData("redirect")]
    public async Task UnavailableRemoteChangelogFallsBackToBundledVersion(string failure)
    {
        using var http = Client(_ => failure switch
        {
            "offline" => throw new HttpRequestException(),
            "timeout" => throw new TaskCanceledException(),
            "missing" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "redirect" => new HttpResponseMessage(HttpStatusCode.Found),
            "oversized" => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("## [1.1.1]\n- " + new string('x', 1024 * 1024)) },
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("## [1.1.2]\n- Future") }
        });
        var version = new Version(1, 1, 1);
        var notes = await new GitHubAppUpdates(http).GetWhatsNewAsync(version, $"1.1.1+{new string('b', 40)}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(notes);
        Assert.Equal(WhatsNew.ForVersion(version)!.Releases[0].Changes, notes.Releases[0].Changes);
    }

    [Fact]
    public async Task ClosingTheDialogCancelsChangelogLoading()
    {
        using var closed = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var http = Client(_ =>
        {
            closed.Cancel();
            throw new TaskCanceledException();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitHubAppUpdates(http)
            .GetWhatsNewAsync(new Version(1, 1, 1), $"1.1.1+{new string('b', 40)}", closed.Token));
    }

    [Fact]
    public async Task LatestPublishedReleaseSelectsTheMatchingArchitecture()
    {
        const string notes = "- Added profile sharing\n- Fixed asset loading";
        using var http = Client(request =>
        {
            Assert.Equal(Api, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.NotEmpty(request.Headers.UserAgent);
            return Release(extraAsset: true, notes: notes);
        });
        var updates = new GitHubAppUpdates(http);

        var result = await updates.GetLatestAsync(new Version(1, 2, 2, 0), "x64", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(new Version(1, 2, 3, 0), result.Version);
        Assert.Equal($"https://github.com/ShadowNineX/Molly/releases/tag/v1.2.3", result.ReleaseUri.AbsoluteUri);
        Assert.Equal(Asset, result.AssetUri.AbsoluteUri);
        Assert.Equal(Package.LongLength, result.Size);
        Assert.Equal(Digest, result.Sha256);
        Assert.Equal(notes, result.ReleaseNotes);
    }

    [Theory]
    [InlineData("1.2.3.0")]
    [InlineData("1.2.3.1")]
    [InlineData("1.3.0.0")]
    public async Task LatestEqualOrOlderVersionDoesNotPrompt(string installed)
    {
        using var http = Client(_ => Release());
        var updates = new GitHubAppUpdates(http);

        var result = await updates.CheckLatestAsync(Version.Parse(installed), "x64", TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(new Version(1, 2, 3, 0), result.LatestVersion);
        Assert.Null(result.Update);
    }

    [Theory]
    [InlineData("v1.2.3-beta")]
    [InlineData("v01.2.3")]
    [InlineData("1.2.3")]
    [InlineData("v1.2.3.0")]
    [InlineData("v65536.2.3")]
    public async Task NoncanonicalReleaseTagsCannotSelectAssets(string tag)
    {
        using var http = Client(_ => Release(tag: tag));
        var updates = new GitHubAppUpdates(http);

        Assert.Null(await updates.CheckLatestAsync(new Version(1, 0, 0, 0), "x64", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("https://github.com/AnotherOwner/Molly/releases/download/v1.2.3/Molly-win-x64.exe")]
    [InlineData("http://github.com/ShadowNineX/Molly/releases/download/v1.2.3/Molly-win-x64.exe")]
    [InlineData("https://github.com/ShadowNineX/Molly/releases/download/v1.2.4/Molly-win-x64.exe")]
    [InlineData("https://github.com/ShadowNineX/Molly/releases/download/v1.2.3/Molly-win-x64.msix")]
    [InlineData(Asset + "?download=1")]
    public async Task UnexpectedAssetLocationsCannotBeInstalled(string asset)
    {
        using var http = Client(_ => Release(asset: asset));
        var updates = new GitHubAppUpdates(http);

        Assert.Null(await updates.GetLatestAsync(new Version(1, 0, 0, 0), "x64", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task MissingArchitectureDoesNotPrompt()
    {
        using var http = Client(_ => Release());
        var updates = new GitHubAppUpdates(http);

        Assert.Null(await updates.GetLatestAsync(new Version(1, 0, 0, 0), "arm64", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnpublishedReleaseDoesNotPrompt()
    {
        using var http = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var updates = new GitHubAppUpdates(http);

        Assert.Null(await updates.GetLatestAsync(new Version(1, 0, 0, 0), "x64", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FailedReleaseCheckSurfacesTheHttpStatus(HttpStatusCode status)
    {
        using var http = Client(_ => new HttpResponseMessage(status));
        var updates = new GitHubAppUpdates(http);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            updates.GetLatestAsync(new Version(1, 0, 0, 0), "x64", TestContext.Current.CancellationToken));

        Assert.Equal(status, error.StatusCode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DraftsAndPrereleasesCannotPrompt(bool draft, bool prerelease)
    {
        using var http = Client(_ => Release(draft: draft, prerelease: prerelease));
        var updates = new GitHubAppUpdates(http);

        Assert.Null(await updates.GetLatestAsync(new Version(1, 0, 0, 0), "x64", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReleaseWithoutSha256CannotPrompt()
    {
        using var http = Client(_ => Release(digest: "null"));
        var updates = new GitHubAppUpdates(http);

        Assert.Null(await updates.GetLatestAsync(new Version(1, 0, 0, 0), "x64", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DownloadAcceptsGitHubAssetRedirectAndVerifiesPackage()
    {
        const string cdn = "https://release-assets.githubusercontent.com/package";
        using var http = Client(request => request.RequestUri?.AbsoluteUri switch
        {
            Asset => Redirect(cdn),
            cdn => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Package) },
            _ => throw new InvalidOperationException("The update requested an unexpected URL."),
        });
        var updates = new GitHubAppUpdates(http);
        using var destination = new MemoryStream();
        var progress = new DownloadProgress();

        await updates.DownloadAsync(Candidate(), "x64", destination, progress, TestContext.Current.CancellationToken);

        Assert.Equal(Package, destination.ToArray());
        Assert.Equal(0L, progress.Updates[0].DownloadedBytes);
        Assert.Equal(Package.LongLength, progress.Updates[^1].DownloadedBytes);
        Assert.Equal(100d, progress.Updates[^1].Percent);
    }

    [Theory]
    [InlineData("https://example.com/package")]
    [InlineData("http://release-assets.githubusercontent.com/package")]
    [InlineData("https://release-assets.githubusercontent.com:8443/package")]
    [InlineData("https://release-assets.githubusercontent.com.example.com/package")]
    [InlineData("https://unexpected@release-assets.githubusercontent.com/package")]
    public async Task DownloadRejectsUntrustedRedirectBeforeMakingAnotherRequest(string redirect)
    {
        using var http = Client(request =>
        {
            Assert.Equal(Asset, request.RequestUri?.AbsoluteUri);
            return Redirect(redirect);
        });
        var updates = new GitHubAppUpdates(http);
        using var destination = new MemoryStream();

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.DownloadAsync(Candidate(), "x64", destination, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(destination.ToArray());
    }

    [Fact]
    public async Task DownloadRejectsAContentLengthMismatchBeforeWriting()
    {
        using var http = Client(_ => PackageResponse(new byte[Package.Length - 1], Package.Length - 1));
        var updates = new GitHubAppUpdates(http);
        using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.DownloadAsync(Candidate(), "x64", destination, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("size does not match", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, destination.Length);
    }

    [Theory]
    [InlineData(-1, "integrity")]
    [InlineData(1, "larger")]
    public async Task DownloadChecksActualBytesIndependentlyOfContentLength(int difference, string expectedMessage)
    {
        using var http = Client(_ => PackageResponse(new byte[Package.Length + difference], Package.Length));
        var updates = new GitHubAppUpdates(http);
        using var destination = new MemoryStream();

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.DownloadAsync(Candidate(), "x64", destination, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(expectedMessage, error.Message, StringComparison.Ordinal);
        Assert.InRange(destination.Length, 0, Package.LongLength);
    }

    [Fact]
    public async Task InterruptedDownloadCanBeRetriedWithAFreshDestination()
    {
        int requests = 0;
        using var http = Client(_ => ++requests == 1
            ? PackageResponse(Package[..^1], Package.Length)
            : PackageResponse(Package, Package.Length));
        var updates = new GitHubAppUpdates(http);
        using var incomplete = new MemoryStream();
        using var retry = new MemoryStream();
        var cancellation = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.DownloadAsync(Candidate(), "x64", incomplete, cancellationToken: cancellation));
        await updates.DownloadAsync(Candidate(), "x64", retry, cancellationToken: cancellation);

        Assert.Equal(Package, retry.ToArray());
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task DownloadRejectsContentOfTheCorrectLengthWithAWrongDigest()
    {
        using var http = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[Package.Length]) });
        var updates = new GitHubAppUpdates(http);
        using var destination = new MemoryStream();

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            updates.DownloadAsync(Candidate(), "x64", destination, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("integrity", exception.Message, StringComparison.Ordinal);
    }

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new FixtureHandler(respond));

    private static AppUpdateRelease Candidate() =>
        new(new Version(1, 2, 3, 0), new Uri("https://github.com/ShadowNineX/Molly/releases/tag/v1.2.3"), new Uri(Asset), Package.LongLength, Digest);

    private static HttpResponseMessage Release(
        string tag = "v1.2.3",
        string asset = Asset,
        string? digest = null,
        bool draft = false,
        bool prerelease = false,
        bool extraAsset = false,
        string? notes = null,
        long? size = null,
        string architecture = "x64",
        bool duplicate = false)
    {
        static string Boolean(bool value) => value ? "true" : "false";
        string assetDigest = digest ?? $"\"sha256:{Digest}\"";
        string additional = extraAsset
            ? """{"name":"Molly-win-arm64.exe","state":"uploaded","size":100},"""
            : "";
        string entry = $$"""
            {"name":"Molly-win-{{architecture}}.exe","state":"uploaded","size":{{size ?? Package.LongLength}},"digest":{{assetDigest}},"browser_download_url":"{{asset}}"}
            """;
        string json = $$"""
            {"tag_name":"{{tag}}","draft":{{Boolean(draft)}},"prerelease":{{Boolean(prerelease)}},"body":{{JsonSerializer.Serialize(notes)}},"assets":[
                {{additional}}
                {{entry}}{{(duplicate ? "," + entry : "")}}
            ]}
            """;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class DownloadProgress : IProgress<AppUpdateProgress>
    {
        public List<AppUpdateProgress> Updates { get; } = [];

        public void Report(AppUpdateProgress value) => Updates.Add(value);
    }

    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri(target) },
    };

    private static HttpResponseMessage PackageResponse(byte[] bytes, long contentLength)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentLength = contentLength;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData(-1L, false)]
    [InlineData(0L, false)]
    [InlineData(1L, true)]
    [InlineData(1073741824L, true)]
    [InlineData(1073741825L, false)]
    [InlineData(long.MaxValue, false)]
    public async Task OnlyPlausibleAssetSizesCanPromptForAnUpdate(long bytes, bool accepted)
    {
        using var http = Client(_ => Release(size: bytes));
        var release = await new GitHubAppUpdates(http).GetLatestAsync(new Version(1, 0), "x64", TestContext.Current.CancellationToken);
        if (accepted)
        {
            Assert.NotNull(release);
            Assert.Equal(bytes, release.Size);
        }
        else Assert.Null(release);
    }

    [Theory]
    [InlineData("sha256:", 63, 'f', false)]
    [InlineData("sha256:", 64, 'a', true)]
    [InlineData("sha256:", 64, 'F', true)]
    [InlineData("sha256:", 64, 'G', false)]
    [InlineData("sha256:", 65, 'f', false)]
    [InlineData("sha1:", 64, 'a', false)]
    [InlineData("", 64, 'a', false)]
    public async Task ReleaseDigestMustSpecifyExactlyOneSha256(string prefix, int count, char digit, bool valid)
    {
        string digest = new(digit, count);
        using var http = Client(_ => Release(digest: JsonSerializer.Serialize(prefix + digest)));
        var release = await new GitHubAppUpdates(http).GetLatestAsync(new Version(1, 0), "x64", TestContext.Current.CancellationToken);
        if (valid)
        {
            Assert.NotNull(release);
            Assert.Equal(digest, release.Sha256);
        }
        else Assert.Null(release);
    }

    [Theory]
    [InlineData("x86")]
    [InlineData("arm64")]
    [InlineData("x64")]
    public async Task ArchitectureSpecificAssetsUseTheMatchingUriAndDigest(string architecture)
    {
        var url = Asset.Replace("x64", architecture, StringComparison.Ordinal);
        using var http = Client(request => request.RequestUri!.AbsoluteUri switch
        {
            Api => Release(asset: url, architecture: architecture),
            var actual when actual == url => PackageResponse(Package, Package.Length),
            _ => throw new InvalidOperationException("Unexpected URL.")
        });
        var updates = new GitHubAppUpdates(http);
        var token = TestContext.Current.CancellationToken;
        var candidate = await updates.GetLatestAsync(new Version(1, 0), architecture, token);
        Assert.NotNull(candidate);
        using var bytes = new MemoryStream();
        await updates.DownloadAsync(candidate, architecture, bytes, cancellationToken: token);
        Assert.Equal(Package, bytes.ToArray());
    }

    [Theory]
    [InlineData("x64")]
    [InlineData("arm64")]
    public async Task DuplicateArchitectureAssetsCannotPrompt(string architecture)
    {
        var url = Asset.Replace("x64", architecture, StringComparison.Ordinal);
        using var http = Client(_ => Release(asset: url, architecture: architecture, duplicate: true));
        Assert.Null(await new GitHubAppUpdates(http).GetLatestAsync(
            new Version(1, 0), architecture, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("size")]
    [InlineData("digest")]
    [InlineData("revision")]
    [InlineData("architecture")]
    [InlineData("uri")]
    public async Task DownloadRevalidatesTheSelectedAssetBeforeMakingAnyRequest(string change)
    {
        int calls = 0;
        using var http = Client(_ => { calls++; return PackageResponse(Package, Package.Length); });
        var candidate = change switch
        {
            "size" => Candidate() with { Size = 1073741825L },
            "digest" => Candidate() with { Sha256 = new string('x', 64) },
            "revision" => Candidate() with { Version = new Version(1, 2, 3, 1) },
            "uri" => Candidate() with { AssetUri = new Uri(Asset + "?extra=1") },
            _ => Candidate()
        };
        var architecture = change == "architecture" ? "arm64" : "x64";
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => new GitHubAppUpdates(http)
            .DownloadAsync(candidate, architecture, output, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, calls);
        Assert.Equal(0, output.Length);
    }
}
