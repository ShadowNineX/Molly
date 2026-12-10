using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Molly.Presentation;

namespace Molly.Views;

public sealed partial class ModDetailsDialog : ContentDialog
{
    public ModDetailsDialog(CatalogEntry entry, bool hasOAuthToken)
    {
        InitializeComponent();
        Title = entry.Name;
        PrimaryButtonText = "Choose file";
        DescriptionText.Text = entry.Description;

        if (!hasOAuthToken)
        {
            CredentialHint.Text = "Some files require a read-only OAuth token to download.";
            CredentialHint.Visibility = Visibility.Visible;
        }

        if (entry.ThumbnailUri is { } uri)
        {
            ThumbnailFrame.Visibility = Visibility.Visible;
            ThumbnailImage.Source = new BitmapImage(uri);
        }

        var metadata = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(entry.Author)) metadata.Add($"By {entry.Author}");
        if (entry.ApprovalLabel is { } approval) metadata.Add(approval);
        var mod = entry.Remote;
        if (!string.IsNullOrWhiteSpace(mod.Version)) metadata.Add($"Version {mod.Version}");
        if (mod.UpdatedAt is { } updated) metadata.Add($"Updated {updated.LocalDateTime:d}");
        if (mod.DownloadCount is long downloads) metadata.Add($"{downloads:N0} downloads");

        MetadataText.Text = string.Join(" · ", metadata);
        MetadataText.Visibility = metadata.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnThumbnailFailed(object sender, ExceptionRoutedEventArgs e) =>
        ThumbnailFrame.Visibility = Visibility.Collapsed;
}
