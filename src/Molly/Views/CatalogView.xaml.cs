using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Molly.Core.ModIo;
using VirtualKey = Windows.System.VirtualKey;

namespace Molly.Views;

public sealed partial class CatalogView : UserControl
{
    private MainPage? _owner;
    private bool _hasSearched;

    public CatalogView()
    {
        InitializeComponent();
    }

    internal void Initialize(MainPage owner)
    {
        _owner = owner;
        CatalogList.ItemsSource = owner.ViewModel.SearchResults;
    }

    internal void RefreshControls(bool busy, bool hasCredentials)
    {
        if (_owner is not { } owner)
        {
            return;
        }

        CatalogEmptyState.Visibility = owner.ViewModel.SearchResults.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CatalogCredentialsButton.Visibility = hasCredentials ? Visibility.Collapsed : Visibility.Visible;
        CatalogEmptyTitle.Text = !hasCredentials ? "Connect to mod.io" : _hasSearched ? "No results to display" : "Find a mod";
        CatalogEmptyText.Text = !hasCredentials
            ? "Save a read-only OAuth token or an API key to browse Deep Rock Galactic mods."
            : _hasSearched ? "Try a different search, or clear the search field to browse." : "Search by name, or run an empty search to browse.";

        SearchButton.IsEnabled = !busy && hasCredentials;
        CatalogList.IsEnabled = !busy;
    }

    internal void UpdateViewport(double gutter, bool shortViewport)
    {
        CatalogTitle.Margin = new Thickness(gutter, shortViewport ? 13 : 25, gutter, shortViewport ? 11 : 22);
        CatalogTitle.FontSize = shortViewport ? 27 : 33;
        CatalogContent.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 8 : 14);
        CatalogEmptyState.Padding = new Thickness(shortViewport ? 16 : 28);
    }

    internal void FocusSearch() => CatalogSearchInput.Focus(FocusState.Programmatic);

    private void ShowSettings(object sender, RoutedEventArgs e) => _owner?.NavigateToSettings();

    private async void SearchCatalog(object sender, RoutedEventArgs e) => await SearchAsync();

    private async void OnCatalogKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SearchAsync();
        }
    }

    private async Task SearchAsync()
    {
        if (_owner is not { } owner)
        {
            return;
        }

        _hasSearched = true;
        await owner.RunAsync(
            () => owner.ViewModel.SearchAsync(CatalogSearchInput.Text.Trim()),
            "Molly could not search mod.io. Check your connection and credentials, then try again.");
    }

    private async void AddCatalogMod(object sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner || sender is not Button { DataContext: ModIoMod mod })
        {
            return;
        }

        await owner.RunAsync(async () =>
        {
            IReadOnlyList<ModIoFile> files = await owner.ViewModel.GetRemoteFilesAsync(mod.Id);
            if (files.Count == 0)
            {
                owner.ViewError = "This mod has no available Windows files.";
                return;
            }

            long? fileId = await owner.ChooseRemoteFileAsync(mod, files, "Add selected file");
            if (fileId is long selectedFileId)
            {
                await owner.ViewModel.AddRemoteAsync(mod.Id, selectedFileId);
            }
        }, "Molly could not retrieve or download this mod’s files. Check your connection and mod.io credentials.");
    }
}
