using Microsoft.UI.Xaml;
using Molly.Core.ModIo;

namespace Molly.Presentation;

public sealed record CatalogEntry(ModIoMod Remote)
{
    public string Name => Remote.Name;
    public string Summary => Remote.Summary;
    public Uri ProfileUrl => new(Remote.ProfileUrl);
    public Uri? ThumbnailUri => Remote.ThumbnailUri;
    public Visibility ThumbnailFallbackVisibility => ThumbnailUri is null ? Visibility.Visible : Visibility.Collapsed;
    public string Description => Remote.Description ?? Remote.Summary;
    public string? Author => Remote.Author;
    public string? Byline => Author is { Length: > 0 } author ? $"By {author}" : null;
    public Visibility BylineVisibility => Byline is null ? Visibility.Collapsed : Visibility.Visible;
    public string? ApprovalLabel => Remote.ApprovalCategory?.ToString();
    public Visibility ApprovalVisibility => Remote.ApprovalCategory is null ? Visibility.Collapsed : Visibility.Visible;

    public override string ToString() => Name;

    public string? Downloads => Remote.DownloadCount is long count ? CompactNumber(count) : null;
    public string? PositiveRating => Remote.PositiveRatingPercent is int percent ? $"{percent}%" : null;
    public string? Rank => Remote.PopularityRank is int rank ? $"#{CompactNumber(rank)}" : null;
    public Visibility DownloadsVisibility => Downloads is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RatingVisibility => PositiveRating is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility RankVisibility => Rank is null ? Visibility.Collapsed : Visibility.Visible;
    public string DownloadHint => $"{Remote.DownloadCount:N0} downloads";
    public string RatingHint => Remote.RatingCount is int ratings
        ? $"{PositiveRating} positive from {ratings:N0} ratings" : $"{PositiveRating} positive ratings";
    public string RankHint => $"Popularity rank {Remote.PopularityRank:N0}";
    public string DownloadLabel => $"Download {Name}";

    private static string CompactNumber(long number) => number switch
    {
        >= 1_000_000 => $"{number / 1_000_000d:0.#}M",
        >= 1_000 => $"{number / 1_000d:0.#}K",
        _ => $"{number:N0}",
    };
}
