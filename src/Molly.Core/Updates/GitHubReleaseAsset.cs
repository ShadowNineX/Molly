using System.Net;
using System.Security.Cryptography;

namespace Molly.Core.Updates;

internal sealed record GitHubReleaseAsset(Uri DownloadUri, long Size, string Sha256)
{
    internal async Task DownloadAsync(HttpClient client, Stream destination, CancellationToken cancellationToken,
        Action<int, long>? report = null)
    {
        using var response = await OpenAsync(client, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != Size)
            throw new InvalidDataException("The package size does not match the GitHub release.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        report?.Invoke(0, 0);
        int previousPercent = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            total += read;
            if (total > Size)
                throw new InvalidDataException("The package is larger than the GitHub release specifies.");

            hash.AppendData(buffer.AsSpan(0, read));
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            int percent = (int)(100 * total / Size);
            if (percent != previousPercent)
            {
                report?.Invoke(percent, total);
                previousPercent = percent;
            }
        }

        if (total != Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The package did not pass its release integrity check.");
    }

    private async Task<HttpResponseMessage> OpenAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var request = Get(DownloadUri);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.SeeOther))
            return response;

        using (response)
        {
            if (response.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } location ||
                location.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("GitHub redirected the package to an unexpected download host.");

            using var redirected = Get(location);
            return await client.SendAsync(redirected, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
    }

    internal static HttpRequestMessage Get(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Molly-App-Updates");
        return request;
    }
}
