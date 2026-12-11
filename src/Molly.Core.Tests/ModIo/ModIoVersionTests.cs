using System.Net;
using System.Text;
using Molly.Core.ModIo;
using Molly.Core.Profiles;

namespace Molly.Core.Tests.ModIo;

public sealed class ModIoVersionTests
{
    [Theory]
    [InlineData(ModIoCredentialKind.ApiKey)]
    [InlineData(ModIoCredentialKind.OAuthToken)]
    public async Task PinnedWindowsFileRemainsSelectableAfterNewRelease(ModIoCredentialKind credentialKind)
    {
        using var handler = new VersionHandler(credentialKind);
        using var client = new ModIoClient(new ModIoCredential(credentialKind, "fixture-value"), null, handler);
        var cancellation = TestContext.Current.CancellationToken;

        var mod = await client.GetModAsync(42, cancellation);
        var files = await client.GetFilesAsync(mod.Id, cancellation);
        var current = await client.ResolveAsync(mod.Id, cancellationToken: cancellation);
        var pinned = await client.ResolveAsync(mod.Id, 81, cancellation);

        Assert.Equal(82, mod.LatestFileId);
        Assert.Equal([82L, 81L], files.Select(file => file.Id));
        Assert.Equal(82, current.File.Id);
        Assert.Equal("2.0", current.File.Version);
        Assert.Equal(81, pinned.File.Id);
        Assert.Equal("1.0", pinned.File.Version);
        Assert.Equal([60L], pinned.DependencyIds);
    }

    [Theory]
    [InlineData(ModIoCredentialKind.ApiKey, "https://mod.io/g/drg/m/test-archive", 82L)]
    [InlineData(ModIoCredentialKind.OAuthToken, "https://mod.io/g/drg/m/test-archive", 82L)]
    [InlineData(ModIoCredentialKind.ApiKey, "https://mod.io/g/drg/m/test-archive#42", 82L)]
    [InlineData(ModIoCredentialKind.OAuthToken, "https://mod.io/g/drg/m/test-archive#42", 82L)]
    [InlineData(ModIoCredentialKind.ApiKey, "https://mod.io/g/drg/m/test-archive#42/81", 81L)]
    [InlineData(ModIoCredentialKind.OAuthToken, "https://mod.io/g/drg/m/test-archive#42/81", 81L)]
    public async Task PastedLinkResolvesTheExpectedWindowsFileAndDependencies(
        ModIoCredentialKind credentialKind, string link, long expectedFileId)
    {
        using var handler = new VersionHandler(credentialKind);
        using var client = new ModIoClient(new ModIoCredential(credentialKind, "fixture-value"), null, handler);

        var selected = await client.ResolveAsync(link, TestContext.Current.CancellationToken);

        Assert.Equal(42L, selected.Mod.Id);
        Assert.Equal(expectedFileId, selected.File.Id);
        Assert.Equal("test.zip", selected.File.Name);
        Assert.Equal([60L], selected.DependencyIds);
    }

    [Fact]
    public async Task UpdateReviewAndVersionPickerUseTheLiveWindowsFile()
    {
        using var handler = new VersionHandler(ModIoCredentialKind.OAuthToken, latestConsoleOnly: true,
            hasWindowsReleaseId: true);
        using var client = new ModIoClient(new(ModIoCredentialKind.OAuthToken, "fixture-value"), null, handler);
        var cancellation = TestContext.Current.CancellationToken;

        var mod = await client.GetModAsync(42, cancellation);
        Assert.Equal(82, mod.LatestFileId);
        Assert.Null(mod.Version);

        var current = new ProfileMod(Guid.NewGuid(), "Test", "test.zip", ModIoId: 42, ModIoFileId: 82);
        var review = await ModIoUpdateReview.CheckAsync([current], client.GetModAsync, cancellation);
        Assert.Empty(review.Issues);
        Assert.Empty(review.Updates);
    }

    [Fact]
    public async Task WrongModMetadataIsRejectedBeforeListingVersions()
    {
        using var handler = new VersionHandler(ModIoCredentialKind.OAuthToken, responseModId: 95);
        using var client = new ModIoClient(new ModIoCredential(ModIoCredentialKind.OAuthToken, "fixture-value"), null, handler);

        var error = await Assert.ThrowsAsync<ModIoException>(() => client.GetModAsync(42, TestContext.Current.CancellationToken));

        Assert.Contains("metadata", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DefaultDownloadSelectsLatestWindowsVersionWhenNewestFileIsConsoleOnly(bool hasWindowsReleaseId)
    {
        using var handler = new VersionHandler(ModIoCredentialKind.OAuthToken, latestConsoleOnly: true,
            hasWindowsReleaseId: hasWindowsReleaseId);
        using var client = new ModIoClient(new(ModIoCredentialKind.OAuthToken, "fixture-value"), null, handler);

        var selected = await client.ResolveAsync(42, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(82, selected.File.Id);
        Assert.Equal("2.0", selected.File.Version);
        Assert.Equal([60L], selected.DependencyIds);
    }

    private sealed class VersionHandler(ModIoCredentialKind credentialKind, long responseModId = 42,
        bool latestConsoleOnly = false, bool hasWindowsReleaseId = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = Assert.IsType<Uri>(request.RequestUri, exactMatch: false);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("api.mod.io", uri.Host);
            Assert.Equal("windows", Assert.Single(request.Headers.GetValues("X-Modio-Platform")));
            if (credentialKind == ModIoCredentialKind.ApiKey)
            {
                Assert.Contains("api_key=fixture-value", uri.Query, StringComparison.Ordinal);
                Assert.Null(request.Headers.Authorization);
            }
            else
            {
                Assert.DoesNotContain("api_key", uri.Query, StringComparison.Ordinal);
                Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
                Assert.Equal("fixture-value", request.Headers.Authorization?.Parameter);
            }

            const string modPath = "/v1/games/2475/mods/42";
            string json = uri.AbsolutePath switch
            {
                "/v1/games/2475/mods" when uri.Query.Contains("name_id=test-archive", StringComparison.Ordinal) =>
                    """{"data":[{"id":42,"name":"Test archive","name_id":"test-archive","modfile":{"id":82}}]}""",
                modPath when hasWindowsReleaseId => """
                    {"id":42,"name":"Test archive","name_id":"test-archive","modfile":{"id":90,"version":"Console"},
                     "platforms":[{"platform":"windows","modfile_live":82}]}
                    """,
                modPath => $$$"""{"id":{{{responseModId}}},"name":"Test archive","name_id":"test-archive","modfile":{"id":{{{(latestConsoleOnly ? 90 : 82)}}}}}""",
                modPath + "/files" when !hasWindowsReleaseId => """
                    {"result_total":3,"data":[
                      {"id":90,"mod_id":42,"version":"Console","platforms":[{"platform":"xboxone","status":1}]},
                      {"id":82,"mod_id":42,"version":"2.0","platforms":[null,{"platform":"windows","status":1}]},
                      {"id":81,"mod_id":42,"version":"1.0"}
                    ]}
                    """,
                modPath + "/files/81" => """{"id":81,"mod_id":42,"version":"1.0","filename":"test.zip"}""",
                modPath + "/files/82" => """{"id":82,"mod_id":42,"version":"2.0","filename":"test.zip"}""",
                modPath + "/files/90" when !hasWindowsReleaseId =>
                    """{"id":90,"mod_id":42,"version":"Console","platforms":[{"platform":"xboxone","status":1}]}""",
                modPath + "/dependencies" => """{"result_total":1,"data":[{"mod_id":60}]}""",
                _ => throw new InvalidOperationException("Unexpected mod.io request path."),
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
