using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace Molly.Core.Updates;

public sealed class GitHubAppUpdates(HttpClient httpClient)
{
    private const string Repository = "ShadowNineX/Molly";
    private const long MaximumPackageSize = 1024L * 1024 * 1024;
    private const long MaximumReleaseSize = 1024 * 1024;
    private static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");

    public static string? GitCommit(string? informationalVersion) =>
        informationalVersion?.Split('+', 2) is [_, { Length: 40 or 64 } commit] && commit.All(char.IsAsciiHexDigit)
            ? commit : null;

    public async Task<WhatsNew?> GetWhatsNewAsync(Version installedVersion, string? informationalVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GitCommit(informationalVersion) is { } commit)
        {
            // A branch or tag can move after the executable was built. Only read this build's commit.
            var uri = new Uri($"https://raw.githubusercontent.com/{Repository}/{commit}/CHANGELOG.md");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                using var request = GitHubReleaseAsset.Get(uri);
                using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    await response.Content.LoadIntoBufferAsync(MaximumReleaseSize, timeout.Token);
                    var markdown = await response.Content.ReadAsStringAsync(timeout.Token);
                    if (WhatsNew.Parse(markdown, installedVersion) is { } notes) return notes;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
            {
                // Offline, timed out or malformed response. The portable app carries the same file.
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return WhatsNew.ForVersion(installedVersion);
    }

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
        using var request = GitHubReleaseAsset.Get(LatestRelease);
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

        var asset = new GitHubReleaseAsset(expectedUri, release.Size, release.Sha256);
        await asset.DownloadAsync(httpClient, destination, cancellationToken, (percent, total) =>
            progress?.Report(new AppUpdateProgress("Downloading update", percent) { DownloadedBytes = total }));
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
