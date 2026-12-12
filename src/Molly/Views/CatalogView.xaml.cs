using System.Collections.ObjectModel;
using System.Net;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Molly.Core.ModIo;
using Molly.Presentation;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Molly.Views;

public sealed partial class CatalogView : UserControl
{
    private MainPage? _owner;
    private bool _hasCredentials;
    private int _credentialVersion;
    private bool _requestedLiveCatalog;
    private bool _catalogLoaded;
    private bool _catalogFailed;
    private bool _catalogAuthRejected;
    private bool _nextPageFailed;
    private bool _loadingNextPage;
    private bool _paginationQueued;
    private bool _busy;
    private string? _rateLimitMessage;
    private CancellationTokenSource? _catalogRequest;
    private ScrollViewer? _catalogScroller;
    private int? _nextCatalogOffset;
    private ModIoApprovalCategory _approvalCategory;
    private string _lastTypedQuery = string.Empty;
    private readonly ObservableCollection<CatalogEntry> _liveEntries = new();
    private readonly Dictionary<(Guid ProfileId, long ModId), long?> _downloadRetries = new();
    private (ModIoCatalogSort Sort, ModIoApprovalCategory Category, IReadOnlyList<CatalogEntry> Entries, int? NextOffset)? _defaultCatalog;

    public CatalogView()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            CancelCatalogRequest();
            if (_catalogScroller is not null) _catalogScroller.ViewChanged -= OnCatalogScrolled;
            _catalogScroller = null;
        };
        CatalogList.Loaded += (_, _) =>
        {
            UpdateCardSize(CatalogList.ActualWidth);
            AttachCatalogScroller();
            QueueNextPage();
        };
        var focusSearch = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
        focusSearch.Invoked += (_, args) =>
        {
            if (Visibility != Visibility.Visible) return;
            FocusSearch();
            args.Handled = true;
        };
        KeyboardAccelerators.Add(focusSearch);
    }

    internal void Initialize(MainPage owner)
    {
        _owner = owner;
        CatalogList.ItemsSource = _liveEntries;
    }

    internal void RefreshControls(bool busy, bool hasCredentials)
    {
        if (_owner is null)
        {
            return;
        }

        if (_credentialVersion != _owner.ViewModel.CredentialVersion || (_hasCredentials && !hasCredentials))
        {
            _credentialVersion = _owner.ViewModel.CredentialVersion;
            CancelCatalogRequest();
            _requestedLiveCatalog = false;
            _catalogLoaded = false;
            _catalogFailed = false;
            _catalogAuthRejected = false;
            _nextPageFailed = false;
            _liveEntries.Clear();
            _defaultCatalog = null;
            _nextCatalogOffset = null;
        }
        _hasCredentials = hasCredentials;
        _busy = busy;

        var entries = _liveEntries;
        if (Visibility == Visibility.Visible)
        {
            var model = _owner.ViewModel;
            foreach (var entry in entries)
            {
                var key = (model.ActiveProfileId, entry.Remote.Id);
                bool inProfile = model.IsInActiveProfile(entry.Remote.Id);
                if (inProfile) _downloadRetries.Remove(key);
                entry.UpdateDownloadAction(inProfile, !inProfile && _downloadRetries.ContainsKey(key));
            }
        }

        var searching = _catalogRequest is not null;
        var needsKey = !hasCredentials || _catalogAuthRejected;
        CatalogSectionTitle.Text = $"{entries.Count} {(entries.Count == 1 ? "mod" : "mods")}";
        CatalogSectionTitle.Visibility = ShowWhen(_catalogLoaded && entries.Count > 0);
        CatalogCredentialsButton.Visibility = ShowWhen(needsKey);
        CatalogCredentialsButton.IsEnabled = !busy;
        RefreshCatalogFeedback(searching, needsKey, entries.Count);
        RefreshCatalogActions(busy, searching, needsKey);

        if (hasCredentials && !busy && !_requestedLiveCatalog && Visibility == Visibility.Visible)
        {
            _requestedLiveCatalog = DispatcherQueue.TryEnqueue(StartInitialBrowse);
        }
        QueueNextPage();
    }

    private void RefreshCatalogFeedback(bool searching, bool needsKey, int entryCount)
    {
        CatalogFeedback.Text = searching switch
        {
            true => _rateLimitMessage ?? (_loadingNextPage ? "Loading more mods…" : "Loading mods…"),
            false when needsKey => string.Empty,
            false when _nextPageFailed => "Could not load the next mods.",
            false when _catalogFailed && entryCount > 0 => "Could not refresh mod.io. Showing saved results.",
            _ => string.Empty,
        };
        CatalogFeedback.Visibility = ShowWhen(CatalogFeedback.Text.Length > 0);
        CatalogEmptyState.Visibility = ShowWhen(!searching && (needsKey || entryCount == 0));
        CatalogEmptyTitle.Text = needsKey switch
        {
            true => "Connect to mod.io",
            false when _catalogFailed => "Mods could not load",
            _ => "No matching mods",
        };
        CatalogEmptyHint.Text = needsKey switch
        {
            true when _catalogAuthRejected => "mod.io rejected the saved key or token. Enter a valid API key to try again.",
            true => "Enter an API key to browse and search mods. You can also use a read-only OAuth token from Settings.",
            false when _catalogFailed => "Check your connection and try again.",
            _ => "Try another search or choose a different category.",
        };
    }

    private void RefreshCatalogActions(bool busy, bool searching, bool needsKey)
    {
        RetrySearchButton.Visibility = ShowWhen(!needsKey && _catalogFailed);
        RetrySearchButton.IsEnabled = !busy && !searching;
        ClearCatalogButton.Visibility = ShowWhen(!needsKey && (!_catalogFailed || CatalogSearchInput.Text.Length > 0));
        ClearCatalogButton.IsEnabled = !busy;
        ClearCatalogButton.Content = CatalogSearchInput.Text.Length > 0 ? "Clear search" : "Show all mods";
        RetryCatalogPageButton.Visibility = ShowWhen(!needsKey && _nextPageFailed);
        RetryCatalogPageButton.IsEnabled = !busy && !searching;
        SearchButton.IsEnabled = !busy;
        CatalogSearchInput.IsEnabled = !busy;
        CatalogSortSelector.IsEnabled = !busy && !needsKey;
        AllCategoriesButton.IsEnabled = !busy && !needsKey;
        VerifiedCategoryButton.IsEnabled = !busy && !needsKey;
        ApprovedCategoryButton.IsEnabled = !busy && !needsKey;
        SandboxCategoryButton.IsEnabled = !busy && !needsKey;
        CatalogList.Visibility = ShowWhen(!needsKey);
        CatalogList.IsEnabled = !busy;
    }

    internal void UpdateViewport(double width, double gutter, bool shortViewport)
    {
        CatalogTitle.Margin = new Thickness(gutter, shortViewport ? 13 : 25, gutter, shortViewport ? 11 : 22);
        CatalogTitle.FontSize = shortViewport ? 27 : 33;
        CatalogContent.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 8 : 14);
        CatalogEmptyState.Padding = new Thickness(0, shortViewport ? 8 : 14, 12, 14);
        bool stackSort = width is > 0 and < 610;
        Grid.SetRow(CatalogSortSelector, stackSort ? 1 : 0);
        Grid.SetColumn(CatalogSortSelector, stackSort ? 0 : 2);
        Grid.SetColumnSpan(CatalogSortSelector, stackSort ? 3 : 1);
    }

    internal void FocusSearch() => CatalogSearchInput.Focus(FocusState.Programmatic);

    private void OnCatalogGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateCardSize(e.NewSize.Width);
        if (CatalogList.IsLoaded) AttachCatalogScroller();
        QueueNextPage();
    }

    private void UpdateCardSize(double width)
    {
        if (width <= 0 || CatalogList.ItemsPanelRoot is not ItemsWrapGrid panel) return;

        const double minimumCardWidth = 215;
        var available = Math.Max(1, width - 12);
        var columns = Math.Max(1, (int)Math.Floor(available / minimumCardWidth));
        var cardWidth = Math.Floor(available / columns);
        panel.ItemWidth = cardWidth;
        panel.ItemHeight = Math.Ceiling(142 + Math.Max(0, cardWidth - 22) * 9 / 16);
    }

    private async void StartInitialBrowse()
    {
        if (!_hasCredentials || Visibility != Visibility.Visible || _owner is not { CanShowDialog: true })
        {
            _requestedLiveCatalog = false;
            return;
        }

        await SearchAsync();
    }

    private async void SearchCatalog(object sender, RoutedEventArgs e) => await SubmitSearchAsync();

    private async void EnterCatalogApiKey(object sender, RoutedEventArgs e) => await PromptForApiKeyAsync();

    private async void OnCatalogQueryChanged(object sender, TextChangedEventArgs e)
    {
        var query = CatalogSearchInput.Text.Trim();
        if (string.Equals(query, _lastTypedQuery, StringComparison.Ordinal)) return;

        _lastTypedQuery = query;
        await SearchAsync(debounce: true);
    }

    private async void OnApprovalCategoryChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: string value } || !Enum.TryParse<ModIoApprovalCategory>(value, out var category)) return;

        SetApprovalCategory(category);
        await SearchAsync();
    }

    private void SetApprovalCategory(ModIoApprovalCategory category)
    {
        _approvalCategory = category;
        AllCategoriesButton.IsChecked = category == ModIoApprovalCategory.All;
        VerifiedCategoryButton.IsChecked = category == ModIoApprovalCategory.Verified;
        ApprovedCategoryButton.IsChecked = category == ModIoApprovalCategory.Approved;
        SandboxCategoryButton.IsChecked = category == ModIoApprovalCategory.Sandbox;
    }

    private async void OnCatalogSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_hasCredentials) await SearchAsync();
    }

    private async void RetryCatalogPage(object sender, RoutedEventArgs e) => await SearchAsync(loadMore: true);

    private void OnCatalogScrolled(object? sender, ScrollViewerViewChangedEventArgs e) => QueueNextPage();

    private void AttachCatalogScroller()
    {
        if (_catalogScroller is not null) return;

        CatalogList.ApplyTemplate();
        _catalogScroller = FindCatalogScroller(CatalogList);
        if (_catalogScroller is not null) _catalogScroller.ViewChanged += OnCatalogScrolled;
    }

    private void QueueNextPage()
    {
        if (_paginationQueued || !CanLoadNextPage()) return;

        _paginationQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, LoadNextPage);
    }

    private bool CanLoadNextPage() =>
        !_busy && !_catalogAuthRejected && !_catalogFailed && !_nextPageFailed && _hasCredentials && Visibility == Visibility.Visible &&
        _catalogRequest is null && _nextCatalogOffset.HasValue &&
        _catalogScroller is { ViewportHeight: > 0 } scroll &&
        scroll.ScrollableHeight - scroll.VerticalOffset <= Math.Min(400, scroll.ViewportHeight / 2);

    private async void LoadNextPage()
    {
        // A newly populated grid can still report the empty list's scroll extent.
        if (_catalogScroller is { ScrollableHeight: 0 } && _liveEntries.Count > 0) CatalogList.UpdateLayout();
        _paginationQueued = false;
        if (CanLoadNextPage()) await SearchAsync(loadMore: true);
    }

    private static ScrollViewer? FindCatalogScroller(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is ScrollViewer scroll) return scroll;
            if (FindCatalogScroller(child) is { } nested) return nested;
        }

        return null;
    }

    private async void ClearCatalogSearch(object sender, RoutedEventArgs e)
    {
        if (CatalogSearchInput.Text.Length > 0)
        {
            ClearSearch();
            return;
        }

        SetApprovalCategory(ModIoApprovalCategory.All);
        await SearchAsync();
    }

    private async void OnCatalogKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await SubmitSearchAsync();
        }
        else if (e.Key == VirtualKey.Escape && CatalogSearchInput.Text.Length > 0)
        {
            e.Handled = true;
            ClearSearch();
        }
    }

    private void ClearSearch()
    {
        CatalogSearchInput.Text = string.Empty;
        FocusSearch();
    }

    private async Task SubmitSearchAsync()
    {
        if (_hasCredentials) await SearchAsync();
        if (!_hasCredentials || _catalogAuthRejected) await PromptForApiKeyAsync();
    }

    private async Task PromptForApiKeyAsync()
    {
        if (_owner is not { CanShowDialog: true } owner) return;

        CancelCatalogRequest();
        var query = CatalogSearchInput.Text.Trim();
        var sort = (ModIoCatalogSort)Math.Max(0, CatalogSortSelector.SelectedIndex);
        var category = _approvalCategory;
        await owner.RunAsync(async () =>
        {
            var prompt = new ModIoApiKeyDialog(async (key, cancellationToken) =>
            {
                var page = await owner.ViewModel.ConnectCatalogWithApiKeyAsync(key, query, sort, category, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ApplyCatalogPage(page, query, sort, category, append: false);
                _requestedLiveCatalog = true;
            }) { XamlRoot = XamlRoot };
            await prompt.ShowAsync();
        }, "Molly could not open the mod.io connection prompt.");
    }

    private async Task SearchAsync(bool debounce = false, bool loadMore = false)
    {
        if (_owner is not { } owner || !_hasCredentials || Visibility != Visibility.Visible ||
            (debounce && _catalogAuthRejected))
        {
            return;
        }

        int offset = loadMore ? _nextCatalogOffset.GetValueOrDefault() : 0;
        if (loadMore && (offset == 0 || _catalogRequest is not null)) return;

        var query = CatalogSearchInput.Text.Trim();
        var sort = (ModIoCatalogSort)Math.Max(0, CatalogSortSelector.SelectedIndex);
        var category = _approvalCategory;
        if (!loadMore)
        {
            PrepareCatalogSearch(query, sort, category);
        }

        CancelCatalogRequest();
        _catalogFailed = false;
        _nextPageFailed = false;
        _loadingNextPage = loadMore;
        _rateLimitMessage = null;
        _requestedLiveCatalog = true;
        using var request = new CancellationTokenSource();
        _catalogRequest = request;
        owner.RefreshControls();
        try
        {
            if (debounce) await Task.Delay(TimeSpan.FromMilliseconds(400), request.Token);

            var progress = new Progress<TimeSpan>(wait =>
            {
                if (!ReferenceEquals(_catalogRequest, request)) return;
                _rateLimitMessage = MainPageViewModel.RateLimitMessage(wait);
                owner.RefreshControls();
            });
            var page = await owner.ViewModel.FetchCatalogPageAsync(query, sort, category, offset, request.Token, progress);
            request.Token.ThrowIfCancellationRequested();
            ApplyCatalogPage(page, query, sort, category, loadMore);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A newer search or leaving the catalog cancels this request.
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or IOException or
            UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            RecordCatalogRequestFailure(exception, request, loadMore);
        }
        finally
        {
            if (ReferenceEquals(_catalogRequest, request))
            {
                _catalogRequest = null;
                _rateLimitMessage = null;
                owner.RefreshControls();
            }
        }
    }

    private void RecordCatalogRequestFailure(Exception exception, CancellationTokenSource request, bool loadMore)
    {
        if (request.IsCancellationRequested) return;

        _catalogFailed = !loadMore;
        _nextPageFailed = loadMore;
        _catalogAuthRejected = exception is ModIoException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };
    }

    private void PrepareCatalogSearch(string query, ModIoCatalogSort sort, ModIoApprovalCategory category)
    {
        if (query.Length == 0 && _defaultCatalog is { } cached && cached.Sort == sort && cached.Category == category)
        {
            ReplaceCatalogEntries(cached.Entries);
            _nextCatalogOffset = cached.NextOffset;
            return;
        }

        // A failed search must never leave the previous query's mods available for download.
        _nextCatalogOffset = null;
        _liveEntries.Clear();
    }

    private void ApplyCatalogPage(ModIoCatalogPage page, string query, ModIoCatalogSort sort,
        ModIoApprovalCategory category, bool append)
    {
        var entries = page.Mods.Select(mod => new CatalogEntry(mod)).DistinctBy(entry => entry.Remote.Id);
        if (append)
        {
            var ids = _liveEntries.Select(entry => entry.Remote.Id).ToHashSet();
            foreach (var entry in entries)
            {
                if (ids.Add(entry.Remote.Id)) _liveEntries.Add(entry);
            }
        }
        else ReplaceCatalogEntries(entries);

        _nextCatalogOffset = page.NextOffset;
        _catalogLoaded = true;
        _catalogFailed = false;
        _nextPageFailed = false;
        _catalogAuthRejected = false;
        if (query.Length == 0) _defaultCatalog = (sort, category, _liveEntries.ToArray(), _nextCatalogOffset);
    }

    private void ReplaceCatalogEntries(IEnumerable<CatalogEntry> entries)
    {
        _catalogScroller?.ChangeView(null, 0, null, disableAnimation: true);
        _liveEntries.Clear();
        foreach (var entry in entries) _liveEntries.Add(entry);
    }

    private void CancelCatalogRequest()
    {
        var previous = _catalogRequest;
        _catalogRequest = null;
        previous?.Cancel();
    }

    private async void DownloadCatalogMod(object sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner || sender is not Button { DataContext: CatalogEntry entry }) return;

        await owner.RunAsync(() => DownloadEntryAsync(owner.ViewModel, entry), $"Molly could not download {entry.Name}.");
    }

    private async void OnCatalogEntryClicked(object sender, ItemClickEventArgs e)
    {
        if (_owner is not { } owner || e.ClickedItem is not CatalogEntry entry)
        {
            return;
        }

        await owner.RunAsync(async () =>
        {
            var dialog = new ModDetailsDialog(entry, owner.ViewModel.HasOAuthToken) { XamlRoot = XamlRoot };
            var action = await dialog.ShowAsync();
            if (action == ContentDialogResult.Secondary)
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(entry.ProfileUrl))
                {
                    owner.ViewError = "Windows could not open this mod’s website.";
                }
                return;
            }

            if (action == ContentDialogResult.Primary) await DownloadEntryAsync(owner.ViewModel, entry);
        }, "Molly could not open the mod or load its files. Check your connection and mod.io credentials.");
    }

    private async Task DownloadEntryAsync(MainPageViewModel viewModel, CatalogEntry entry)
    {
        if (viewModel.IsInActiveProfile(entry.Remote.Id)) return;
        var key = (viewModel.ActiveProfileId, entry.Remote.Id);
        _downloadRetries.TryGetValue(key, out var fileId);
        await viewModel.AddRemoteAsync(entry.Remote.Id, fileId, failedFileId => _downloadRetries[key] = failedFileId);
        _downloadRetries.Remove(key);
    }

    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
