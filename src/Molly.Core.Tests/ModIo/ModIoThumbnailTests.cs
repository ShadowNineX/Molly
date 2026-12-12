using System.Net;
using System.Text;
using Molly.Core.ModIo;

namespace Molly.Core.Tests.ModIo;

public sealed class ModIoThumbnailTests
{
    [Theory]
    [InlineData(ModIoCredentialKind.ApiKey)]
    [InlineData(ModIoCredentialKind.OAuthToken)]
    public async Task CachesTheSmallLogoWithoutSendingApiCredentialsToTheCdn(ModIoCredentialKind credentialKind)
    {
        var directory = Directory.CreateTempSubdirectory("molly-thumb-");
        var archive = Path.Combine(directory.FullName, "mod.zip");
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR68AAAAASUVORK5CYII=");
        var cancellation = TestContext.Current.CancellationToken;
        using var handler = new ThumbnailHandler(image);
        using var client = new ModIoClient(new ModIoCredential(credentialKind, "fixture-value"), null, handler);

        try
        {
            var mod = await client.GetModAsync(42, cancellation);
            await client.CacheThumbnailAsync(mod, archive, cancellation);
            await client.CacheThumbnailAsync(mod, archive, cancellation);

            Assert.Equal(1, handler.ThumbnailRequests);
            Assert.Equal(image, ModIoThumbnail.ReadCached(archive));
        }
        finally
        {
            File.Delete(ModIoThumbnail.CachePath(archive));
            directory.Delete();
        }
    }

    private sealed class ThumbnailHandler(byte[] image) : HttpMessageHandler
    {
        public int ThumbnailRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = Assert.IsType<Uri>(request.RequestUri, exactMatch: false);
            if (uri.Host == "api.mod.io")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"id":42,"name":"Test","name_id":"test","logo":{"thumb_320x180":"https://assets.modcdn.io/test.png"}}
                        """, Encoding.UTF8, "application/json")
                });
            }

            Assert.Equal(new Uri("https://assets.modcdn.io/test.png"), uri);
            Assert.Null(request.Headers.Authorization);
            Assert.Empty(uri.Query);
            ThumbnailRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) });
        }
    }

    [Theory]
    [InlineData("https://assets.modcdn.io/art.png", true)]
    [InlineData("https://a.b.MODCDN.IO:443/art.jpg?q=1", true)]
    [InlineData("https://modcdn.io/art.png", false)]
    [InlineData("https://fake-modcdn.io/art.png", false)]
    [InlineData("https://assets.modcdn.io.invalid/art.png", false)]
    [InlineData("https://user@assets.modcdn.io/art.png", false)]
    [InlineData("https://assets.modcdn.io:1234/art.png", false)]
    [InlineData("art.png", false)]
    [InlineData(null, false)]
    public void ArtworkMustUseAnHttpsCdnSubdomain(string? address, bool trusted)
    {
        Assert.Equal(trusted, ModIoMod.TrustedMediaUri(address) is not null);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("ftp")]
    public void ArtworkRejectsProtocolChangesOnTheSameCdnHost(string scheme)
    {
        var image = new UriBuilder(Uri.UriSchemeHttps, "assets.modcdn.io") { Path = "art.png" };
        Assert.Equal(image.Uri, ModIoMod.TrustedMediaUri(image.Uri.AbsoluteUri));
        image.Scheme = scheme;
        image.Port = -1;
        Assert.Null(ModIoMod.TrustedMediaUri(image.Uri.AbsoluteUri));
    }

    [Fact]
    public void ArtworkAddressIsBounded()
    {
        var address = "https://assets.modcdn.io/".PadRight(4096, 'a');
        Assert.NotNull(ModIoMod.TrustedMediaUri(address));
        Assert.Null(ModIoMod.TrustedMediaUri(address + "a"));
    }

    [Theory]
    [InlineData("89504E470D0A1A0A", ".png")]
    [InlineData("FFD8FF", ".jpg")]
    [InlineData("89504E470D0A1A", null)]
    [InlineData("FFD8", null)]
    [InlineData("474946383961", null)]
    [InlineData("", null)]
    public async Task ArtworkRequiresARecognizedSignature(string hex, string? extension)
    {
        var image = Convert.FromHexString(hex);
        using var content = new ByteArrayContent(image);
        Assert.Equal(extension, ModIoThumbnail.ImageExtension(image));
        var result = await ModIoThumbnail.ReadAsync(content, TestContext.Current.CancellationToken);
        if (extension is null) Assert.Null(result);
        else Assert.Equal(image, result);
    }

    [Theory]
    [InlineData(524288, 524288, true)]
    [InlineData(524288, null, true)]
    [InlineData(524289, 524289, false)]
    [InlineData(524289, null, false)]
    [InlineData(524289, 32, false)]
    [InlineData(32, 524289, false)]
    public async Task BothAdvertisedAndActualBytesMustFitTheArtworkLimit(int length, int? advertised, bool accepted)
    {
        byte[] image = new byte[length];
        Convert.FromHexString("FFD8FF").CopyTo(image, 0);
        using var content = new ByteArrayContent(image);
        content.Headers.ContentLength = advertised;
        var result = await ModIoThumbnail.ReadAsync(content, TestContext.Current.CancellationToken);
        if (accepted) Assert.Equal(image, result);
        else Assert.Null(result);
    }
}
