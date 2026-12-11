using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace Molly.Core.Updates;

public sealed class GitHubAppUpdates(HttpClient httpClient)
{
    private const string Repository = "ShadowNineX/Molly";
    private const long MaximumPackageSize = 1024L * 1024 * 1024;
    private const long MaximumReleaseSize = 1024 * 1024;
    private static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");

    public async Task<AppUpdateRelease?> GetLatestAsync(
        Version installedVersion,
        string architecture,
        CancellationToken cancellationToken = default) =>
        (await CheckLatestAsync(installedVersion, architecture, cancellationToken))?.Update;

    public async Task<AppUpdateCheck?> CheckLatestAsync(
        Version installedVersion,
        string architecture,
        CancellationToken cancellationToken = default)
    {
        string assetName = AssetName(architecture);
        using var request = Get(LatestRelease);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaximumReleaseSize, cancellationToken);
        var release = await response.Content.ReadFromJsonAsync(UpdateJsonContext.Default.GitHubRelease, cancellationToken);
        if (release is not { Draft: false, Prerelease: false, Tag: { } tag, Assets: { } assets } ||
            ParseTag(tag) is not { } version)
        {
            return null;
        }

        if (version <= installedVersion)
        {
            return new AppUpdateCheck(version, null);
        }

        var matches = assets.Where(asset => string.Equals(asset?.Name, assetName, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches is not [GitHubAsset { State: "uploaded", Size: > 0 and <= MaximumPackageSize } asset] ||
            !TryGetSha256(asset.Digest, out string sha256))
        {
            return null;
        }

        var assetUri = ExpectedAssetUri(tag, assetName);
        if (!string.Equals(asset.DownloadUrl, assetUri.AbsoluteUri, StringComparison.Ordinal))
        {
            return null;
        }

        var update = new AppUpdateRelease(version, new Uri($"https://github.com/{Repository}/releases/tag/{tag}"), assetUri, asset.Size, sha256)
        {
            ReleaseNotes = release.Body,
        };
        return new AppUpdateCheck(version, update);
    }

    public async Task DownloadAsync(
        AppUpdateRelease release,
        string architecture,
        Stream destination,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string tag = $"v{release.Version.ToString(3)}";
        var expectedUri = ExpectedAssetUri(tag, AssetName(architecture));
        if (ParseTag(tag) != release.Version || release.AssetUri != expectedUri ||
            release.Size is <= 0 or > MaximumPackageSize || !IsSha256(release.Sha256))
        {
            throw new InvalidDataException("This release has invalid update package metadata.");
        }

        using var response = await GetReleaseAssetAsync(expectedUri, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != release.Size)
        {
            throw new InvalidDataException("The update package size does not match the release.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0;
        progress?.Report(new AppUpdateProgress("Downloading update", 0) { DownloadedBytes = 0 });
        int previousPercent = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            total += read;
            if (total > release.Size)
            {
                throw new InvalidDataException("The update package is larger than the release specifies.");
            }

            hash.AppendData(buffer.AsSpan(0, read));
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            int percent = (int)(100 * total / release.Size);
            if (percent != previousPercent)
            {
                progress?.Report(new AppUpdateProgress("Downloading update", percent) { DownloadedBytes = total });
                previousPercent = percent;
            }
        }

        if (total != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The update package did not pass its release integrity check.");
        }
    }

    private async Task<HttpResponseMessage> GetReleaseAssetAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = Get(uri);
        var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect or HttpStatusCode.SeeOther))
        {
            return response;
        }

        using (response)
        {
            if (response.Headers.Location is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo.Length: 0 } location ||
                location.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
            {
                throw new InvalidDataException("GitHub redirected the update to an unexpected download host.");
            }

            using var redirected = Get(location);
            return await httpClient.SendAsync(redirected, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
    }

    private static HttpRequestMessage Get(Uri uri)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd("Molly-App-Updates");
        return request;
    }

    private static string AssetName(string architecture) => architecture switch
    {
        "x64" => "Molly-win-x64.exe",
        "x86" => "Molly-win-x86.exe",
        "arm64" => "Molly-win-arm64.exe",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), "This package architecture cannot be updated."),
    };

    private static Uri ExpectedAssetUri(string tag, string assetName) =>
        new($"https://github.com/{Repository}/releases/download/{tag}/{assetName}");

    private static Version? ParseTag(string tag)
    {
        if (tag.Length is < 6 or > 18 || tag[0] != 'v' ||
            !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.Major > ushort.MaxValue || version.Minor > ushort.MaxValue || version.Build > ushort.MaxValue ||
            tag != $"v{version.ToString(3)}")
        {
            return null;
        }

        return new Version(version.Major, version.Minor, version.Build, 0);
    }

    private static bool TryGetSha256(string? digest, out string sha256)
    {
        sha256 = digest is not null && digest.StartsWith("sha256:", StringComparison.Ordinal) ? digest[7..] : "";
        return IsSha256(sha256);
    }

    private static bool IsSha256(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigit);
}

internal sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string? Tag,
    [property: JsonPropertyName("draft")] bool? Draft,
    [property: JsonPropertyName("prerelease")] bool? Prerelease,
    [property: JsonPropertyName("assets")] GitHubAsset?[]? Assets,
    [property: JsonPropertyName("body")] string? Body);

internal sealed record GitHubAsset(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("digest")] string? Digest,
    [property: JsonPropertyName("browser_download_url")] string? DownloadUrl);

[JsonSerializable(typeof(GitHubRelease))]
internal sealed partial class UpdateJsonContext : JsonSerializerContext;
