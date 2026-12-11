namespace Molly.Core.Updates;

public sealed record AppUpdateRelease(Version Version, Uri ReleaseUri, Uri AssetUri, long Size, string Sha256)
{
    public string? ReleaseNotes { get; init; }
}

public sealed record AppUpdateCheck(Version LatestVersion, AppUpdateRelease? Update);

public sealed record AppUpdateProgress(string Stage, double? Percent)
{
    public long? DownloadedBytes { get; init; }
}
