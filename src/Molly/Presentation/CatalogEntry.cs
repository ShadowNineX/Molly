using System.ComponentModel;
using Microsoft.UI.Xaml;
using Molly.Core.ModIo;

namespace Molly.Presentation;

public sealed class CatalogEntry(ModIoMod remote) : INotifyPropertyChanged
{
    private bool _canRetryDownload;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ModIoMod Remote { get; } = remote;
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
    public string DownloadAction => _canRetryDownload ? "Retry download" : "Download";
    public string DownloadLabel => _canRetryDownload ? $"Retry download for {Name}" : $"Download {Name}";
    public string DownloadTooltip => _canRetryDownload ? "Try this download again" : "Download the latest Windows version";

    internal void UpdateDownloadAction(bool canRetry)
    {
        if (_canRetryDownload == canRetry) return;

        _canRetryDownload = canRetry;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadAction)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DownloadTooltip)));
    }

    private static string CompactNumber(long number) => number switch
    {
        >= 1_000_000 => $"{number / 1_000_000d:0.#}M",
        >= 1_000 => $"{number / 1_000d:0.#}K",
        _ => $"{number:N0}",
    };
}
