using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Molly.Core.Updates;

namespace Molly.Views;

public sealed partial class WhatsNewDialog : ContentDialog
{
    private WhatsNew? _notes;
    private bool _includeOlder;

    internal WhatsNewDialog(XamlRoot root)
    {
        InitializeComponent();
        XamlRoot = root;
        SizeToWindow();
        Opened += (_, _) => root.Changed += OnRootChanged;
        Closed += (_, _) => root.Changed -= OnRootChanged;
    }

    internal async Task ShowNotesAsync(Func<CancellationToken, Task<WhatsNew?>> load)
    {
        using var loading = new CancellationTokenSource();
        Closing += (_, _) => loading.Cancel();
        var showing = ShowAsync();
        try
        {
            var notes = await load(loading.Token);
            if (notes is null)
            {
                Status.Text = "No changelog is available for this build.";
            }
            else if (!loading.IsCancellationRequested)
            {
                _notes = notes;
                Releases.ItemsSource = notes.VisibleReleases(includeOlder: false);
                Status.Visibility = Visibility.Collapsed;
                NotesScroller.Visibility = Visibility.Visible;
                if (notes.Releases.Count > 1) SecondaryButtonText = "Load older versions";
            }
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested) { }
        await showing;
    }

    private void ToggleOlderVersions(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_notes is null) return;
        _includeOlder = !_includeOlder;
        SecondaryButtonText = _includeOlder ? "Show current version" : "Load older versions";
        Releases.ItemsSource = _notes.VisibleReleases(_includeOlder);
        NotesScroller.UpdateLayout();
        if (Releases.ContainerFromIndex(_includeOlder ? 1 : 0) is FrameworkElement entry)
            entry.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SizeToWindow();

    private void SizeToWindow()
    {
        Body.Width = Math.Clamp(XamlRoot.Size.Width - 96, 220, 448);
        Body.MaxHeight = Math.Clamp(XamlRoot.Size.Height - 220, 96, 440);
    }
}
