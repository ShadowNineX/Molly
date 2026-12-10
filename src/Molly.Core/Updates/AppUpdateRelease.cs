namespace Molly.Core.Updates;

public sealed record AppUpdateRelease(Version Version, Uri ReleaseUri, Uri AssetUri, long Size, string Sha256);

public sealed record AppUpdateProgress(string Stage, double? Percent);
