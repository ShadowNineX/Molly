using System.Net;

namespace Molly.Core.ModIo;

public enum ModIoCatalogSort
{
    MostDownloaded,
    TrendingToday,
    TopRated,
    RecentlyUpdated,
    Newest,
    Relevance,
}

public enum ModIoApprovalCategory
{
    All,
    Verified,
    Approved,
    Sandbox,
}

public sealed record ModIoCatalogPage(IReadOnlyList<ModIoMod> Mods, int? NextOffset);

public sealed record ModIoMod(
    long Id,
    string Name,
    string Slug,
    string Summary,
    string ProfileUrl,
    long? LatestFileId,
    string? Version)
{
    public Uri? ThumbnailUri => TrustedMediaUri(ThumbnailUrl);

    internal static Uri? TrustedMediaUri(string? address) =>
        address is { Length: <= 4096 } && Uri.TryCreate(address, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        uri.IdnHost.EndsWith(".modcdn.io", StringComparison.OrdinalIgnoreCase) ? uri : null;

    public string? Description { get; init; }
    public string? Author { get; init; }
    public DateTimeOffset? UpdatedAt { get; init; }
    public long? DownloadCount { get; init; }
    public int? PopularityRank { get; init; }
    public int? PositiveRatingPercent { get; init; }
    public int? RatingCount { get; init; }
    public IReadOnlyList<ModIoScreenshot> Screenshots { get; init; } = [];
    public IReadOnlyList<Uri> MediaLinks { get; init; } = [];
    public ModIoApprovalCategory? ApprovalCategory { get; init; }

    internal string? ThumbnailUrl { get; init; }
    internal ModIoFile? WindowsFile { get; init; }
}

public sealed record ModIoScreenshot(Uri Preview, Uri Original);

public sealed record ModIoFile(long Id, string Name, string? Version, long? Size);

public sealed record ModIoResolvedMod(ModIoMod Mod, ModIoFile File, IReadOnlyList<long> DependencyIds);

public sealed class ModIoException(string message, HttpStatusCode? statusCode = null)
    : HttpRequestException(message, null, statusCode)
{
    internal bool Retryable { get; init; }
}
