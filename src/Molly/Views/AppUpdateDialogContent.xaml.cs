using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Molly.Core.Updates;

namespace Molly.Views;

public sealed partial class AppUpdateDialogContent : UserControl
{
    private readonly long _downloadSize;

    internal AppUpdateDialogContent(AppUpdateRelease release, string version, double viewportHeight)
    {
        InitializeComponent();
        _downloadSize = release.Size;
        ReleaseVersion.Text = $"Molly {version}";
        ReleaseSize.Text = FormatSize(_downloadSize);
        GitHubReleaseLink.NavigateUri = release.ReleaseUri;

        NotesText.Text = FormatNotes(release.ReleaseNotes);
        NotesSection.Visibility = NotesText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        NotesScroller.MaxHeight = Math.Clamp(viewportHeight * 0.35, 96, 224);
    }

    internal void BeginDownload()
    {
        DownloadState.Visibility = Visibility.Visible;
        DownloadProgress.Visibility = Visibility.Visible;
        ReportProgress(new AppUpdateProgress("Preparing to download…", null));
    }

    internal void ReportProgress(AppUpdateProgress progress)
    {
        DownloadStatus.Text = progress.DownloadedBytes is { } downloaded && progress.Percent is { } percent
            ? $"Downloading {FormatSize(downloaded)} of {ReleaseSize.Text} ({percent:0}%)"
            : progress.Stage;
        DownloadProgress.IsIndeterminate = progress.Percent is null;
        DownloadProgress.Value = progress.Percent ?? 0;
    }

    internal void EndDownload(string status)
    {
        DownloadStatus.Text = status;
        DownloadProgress.Visibility = Visibility.Collapsed;
    }

    private string FormatSize(long bytes) => _downloadSize switch
    {
        >= 1_000_000 => $"{bytes / 1_000_000d:0.#} MB",
        >= 1_000 => $"{bytes / 1_000d:0.#} KB",
        _ => $"{bytes:N0} B",
    };

    private static string FormatNotes(string? body) =>
        string.Join('\n', (body ?? "").Split('\n')
            .Select(line => line.Trim())
            .Where(line => !line.StartsWith("**Full Changelog**:", StringComparison.Ordinal))
            .Select(FormatNoteLine)).Trim();

    private static string FormatNoteLine(string line)
    {
        if (line is ['-' or '*', ' ', ..])
        {
            return "• " + line[2..];
        }

        string heading = line.TrimStart('#');
        return heading.Length < line.Length && heading.StartsWith(' ') ? heading.TrimStart() : line;
    }
}
