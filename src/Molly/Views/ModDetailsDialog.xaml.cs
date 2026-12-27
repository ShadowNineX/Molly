using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Molly.Core.ModIo;
using Molly.Presentation;

namespace Molly.Views;

public sealed partial class ModDetailsDialog : ContentDialog
{
    private readonly IReadOnlyList<ModIoScreenshot> _screenshots;
    private int _screenshotIndex;

    public ModDetailsDialog(CatalogEntry entry, bool hasOAuthToken, XamlRoot root)
    {
        InitializeComponent();
        XamlRoot = root;
        Title = entry.Name;
        UpdateActions();
        Opened += (_, _) => root.Changed += OnRootChanged;
        Closed += (_, _) => root.Changed -= OnRootChanged;
        DescriptionText.Text = entry.Description;

        if (!entry.CanDownload || !hasOAuthToken)
        {
            CredentialHint.Text = entry.CanDownload
                ? "Some files require a read-only OAuth token to download."
                : "Already in this profile. Manage this mod on the Mods page.";
            CredentialHint.Visibility = Visibility.Visible;
        }

        var mod = entry.Remote;
        _screenshots = mod.Screenshots;
        if (_screenshots.Count > 0)
        {
            Gallery.Visibility = Visibility.Visible;
            ShowScreenshot(0);
        }
        else if (entry.ThumbnailUri is { } uri)
        {
            ThumbnailFrame.Visibility = Visibility.Visible;
            ThumbnailImage.Source = new BitmapImage(uri);
        }

        foreach (var link in mod.MediaLinks)
        {
            bool video = link.IdnHost.EndsWith("youtube.com", StringComparison.Ordinal) || link.IdnHost == "youtu.be";
            MediaLinks.Children.Add(new HyperlinkButton
            {
                Content = video ? "Watch on YouTube" : "View on Sketchfab",
                NavigateUri = link
            });
        }
        if (MediaLinks.Children.Count > 0) MediaLinks.Visibility = Visibility.Visible;

        ShowMetadata(entry, mod);

        void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateActions();

        void UpdateActions()
        {
            bool compact = root.Size.Width < 440;
            string download = compact ? entry.ShortDownloadAction : entry.DownloadAction;
            PrimaryButtonText = entry.CanDownload ? download : string.Empty;
            SecondaryButtonText = compact ? "mod.io" : "View on mod.io";
        }
    }

    private void ShowMetadata(CatalogEntry entry, ModIoMod mod)
    {
        var metadata = new List<string>(7);
        if (!string.IsNullOrWhiteSpace(entry.Author)) metadata.Add($"By {entry.Author}");
        Approval.Category = entry.ApprovalCategory;
        if (!string.IsNullOrWhiteSpace(mod.Version)) metadata.Add($"Version {mod.Version}");
        if (mod.UpdatedAt is { } updated) metadata.Add($"Updated {updated.LocalDateTime:d}");
        if (mod.DownloadCount is long downloads) metadata.Add($"{downloads:N0} downloads");
        if (mod.PositiveRatingPercent is int percent) metadata.Add($"{percent}% positive");
        if (mod.PopularityRank is int rank) metadata.Add($"Popularity #{rank:N0}");

        MetadataText.Text = string.Join(" · ", metadata);
        MetadataText.Visibility = metadata.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnThumbnailFailed(object sender, ExceptionRoutedEventArgs e) =>
        ThumbnailFrame.Visibility = Visibility.Collapsed;

    private void OnScreenshotFailed(object sender, ExceptionRoutedEventArgs e) =>
        ScreenshotError.Visibility = Visibility.Visible;

    private void OnPreviousScreenshot(object sender, RoutedEventArgs e) => ShowScreenshot(_screenshotIndex - 1);
    private void OnNextScreenshot(object sender, RoutedEventArgs e) => ShowScreenshot(_screenshotIndex + 1);

    private void ShowScreenshot(int index)
    {
        if (index < 0 || index >= _screenshots.Count) return;

        _screenshotIndex = index;
        var shot = _screenshots[index];
        ScreenshotError.Visibility = Visibility.Collapsed;
        ScreenshotImage.Source = new BitmapImage(shot.Preview) { DecodePixelWidth = 960 };
        OpenScreenshot.NavigateUri = shot.Original;
        ScreenshotCounter.Text = $"{index + 1} of {_screenshots.Count}";
        PreviousScreenshot.IsEnabled = index > 0;
        NextScreenshot.IsEnabled = index < _screenshots.Count - 1;
    }
}
