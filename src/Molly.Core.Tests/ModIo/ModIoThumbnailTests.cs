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
}
