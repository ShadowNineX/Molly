using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Molly.Core.ModIo;
using Molly.Presentation;

namespace Molly;

public sealed partial class MainPage : Page
{
    private bool _initialized;
    private bool _pageLoaded;
    private bool _handlingAction;
    private DispatcherQueueTimer? _gameStateTimer;

    public MainPage()
    {
        InitializeComponent();
        Mods.Initialize(this);
        Catalog.Initialize(this);
        Settings.Initialize(this);
    }

    public MainPageViewModel ViewModel { get; } = new();

    internal string? ViewError { get; set; }
    internal bool CanShowDialog => _pageLoaded && _initialized && !_handlingAction && !ViewModel.IsBusy;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_pageLoaded) return;

        _pageLoaded = true;
        ViewModel.PropertyChanged += OnViewModelChanged;
        ViewModel.SearchResults.CollectionChanged += OnSearchResultsChanged;
        UpdateViewport(Shell.ActualWidth, Shell.ActualHeight);
        if (!_initialized)
        {
            _initialized = true;
            NavigateToMods();
            await RunAsync(ViewModel.InitializeAsync, "Molly could not read its profiles or Steam installation.");
        }

        if (!_pageLoaded) return;

        ViewModel.RefreshGameState();
        RefreshControls();
        if (_gameStateTimer is null)
        {
            _gameStateTimer = DispatcherQueue.CreateTimer();
            _gameStateTimer.Interval = TimeSpan.FromSeconds(1);
            _gameStateTimer.Tick += OnGameStateTimerTick;
        }

        _gameStateTimer.Start();
        _ = Settings.CheckAppUpdateOnStartupAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_pageLoaded) return;

        _pageLoaded = false;
        _gameStateTimer?.Stop();
        ViewModel.StopLobbyReporting();
        ViewModel.PropertyChanged -= OnViewModelChanged;
        ViewModel.SearchResults.CollectionChanged -= OnSearchResultsChanged;
    }

    private void OnGameStateTimerTick(DispatcherQueueTimer sender, object args) => ViewModel.RefreshGameState();

    private void ShowMods(object sender, RoutedEventArgs e) => NavigateToMods();
    private void ShowCatalog(object sender, RoutedEventArgs e) => NavigateToCatalog();
    private void ShowSettings(object sender, RoutedEventArgs e) => NavigateToSettings();

    internal void NavigateToMods() => SelectSection(Mods);
    internal void NavigateToSettings() => SelectSection(Settings);

    internal void NavigateToCatalog()
    {
        SelectSection(Catalog);
        Catalog.FocusSearch();
    }

    private void SelectSection(UserControl section)
    {
        ModsNavigation.IsChecked = ReferenceEquals(section, Mods);
        CatalogNavigation.IsChecked = ReferenceEquals(section, Catalog);
        SettingsNavigation.IsChecked = ReferenceEquals(section, Settings);
        Mods.Visibility = ShowWhen(ModsNavigation.IsChecked == true);
        Catalog.Visibility = ShowWhen(CatalogNavigation.IsChecked == true);
        Settings.Visibility = ShowWhen(SettingsNavigation.IsChecked == true);
        RefreshControls();
    }

    internal async Task<long?> ChooseRemoteFileAsync(ModIoMod mod, IReadOnlyList<ModIoFile> files,
        string primaryButtonText, long? pinnedFileId = null)
    {
        var choices = new ComboBox
        {
            Header = "Mod file",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        int defaultIndex = 0;
        int pinnedIndex = -1;
        for (int index = 0; index < files.Count; index++)
        {
            ModIoFile file = files[index];
            bool isLatest = file.Id == mod.LatestFileId;
            if (isLatest)
            {
                defaultIndex = index;
            }

            if (file.Id == pinnedFileId)
            {
                pinnedIndex = index;
            }

            var label = new List<string>();
            if (!string.IsNullOrWhiteSpace(file.Version))
            {
                label.Add(file.Version);
            }

            label.Add(file.Name);
            if (file.Size is long size && size >= 0)
            {
                label.Add(FormatFileSize(size));
            }

            if (file.Id == pinnedFileId)
            {
                label.Add("In profile");
            }

            if (isLatest)
            {
                label.Add("Latest release");
            }

            choices.Items.Add(new ComboBoxItem { Content = string.Join(" · ", label), Tag = file.Id });
        }

        choices.SelectedIndex = pinnedIndex >= 0 ? pinnedIndex : defaultIndex;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = mod.Name,
            Content = choices,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = pinnedIndex < 0,
        };
        choices.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            choices.SelectedItem is ComboBoxItem { Tag: long fileId } && fileId != pinnedFileId;

        ContentDialogResult result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary && choices.SelectedItem is ComboBoxItem { Tag: long fileId }
            ? fileId
            : null;
    }

    private static string FormatFileSize(long bytes) => bytes switch
    {
        >= 1024L * 1024L * 1024L => $"{bytes / (1024d * 1024d * 1024d):0.#} GiB",
        >= 1024L * 1024L => $"{bytes / (1024d * 1024d):0.#} MiB",
        >= 1024L => $"{bytes / 1024d:0.#} KiB",
        _ => $"{bytes:N0} B",
    };

    internal static FileOpenPicker CreatePicker(string title, params string[] fileTypes)
    {
        Window owner = App.MainWindow ?? throw new InvalidOperationException("The Molly window is unavailable.");
        var picker = new FileOpenPicker(owner.AppWindow.Id) { Title = title };
        foreach (string fileType in fileTypes)
        {
            picker.FileTypeFilter.Add(fileType);
        }

        return picker;
    }

    internal async Task RunAsync(Func<Task> action, string error)
    {
        if (_handlingAction || ViewModel.IsBusy)
        {
            return;
        }

        _handlingAction = true;
        ViewError = null;
        RefreshControls();

        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            ViewError = "Action canceled.";
        }
        catch (Exception)
        {
            ViewError = error;
        }
        finally
        {
            _handlingAction = false;
            RefreshControls();
            _ = Settings.ShowPendingAppUpdateAsync();
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        RefreshOnDispatcher(e.PropertyName == nameof(MainPageViewModel.ProfileMods));
    }

    private void OnSearchResultsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        RefreshOnDispatcher(refreshMods: false);

    private void RefreshOnDispatcher(bool refreshMods)
    {
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else _ = DispatcherQueue.TryEnqueue(Refresh);

        void Refresh()
        {
            if (refreshMods) Mods.RefreshProfileView();
            else RefreshControls();
        }
    }

    internal void RefreshControls()
    {
        if (!_initialized || !_pageLoaded) return;

        bool busy = _handlingAction || ViewModel.IsBusy;
        bool hasCredentials = ViewModel.HasOAuthToken || ViewModel.HasApiKey;
        SteamState.Text = !ViewModel.HasInstallation
            ? "Choose the game path"
            : ViewModel.IsGameRunning ? "Game running" : "Ready";

        Mods.RefreshControls(busy, hasCredentials);
        Catalog.RefreshControls(busy, hasCredentials);
        Settings.RefreshControls(busy);
        WorkProgress.Visibility = ShowWhen(busy);
        WorkProgress.IsIndeterminate = busy;
        StatusText.Text = ViewError ?? ViewModel.Status;
        StatusText.Style = (Style)Application.Current.Resources[ViewError is null ? "SecondaryTextStyle" : "ErrorTextStyle"];
    }

    private void OnShellSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_initialized) UpdateViewport(e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdateViewport(double width, double height)
    {
        bool compactRail = width < 820;
        RailColumn.Width = new GridLength(compactRail ? 60 : 208);
        ModsNavigationLabel.Visibility = ShowWhen(!compactRail);
        CatalogNavigationLabel.Visibility = ShowWhen(!compactRail);
        SettingsNavigationLabel.Visibility = ShowWhen(!compactRail);
        InstallationShortcutLabel.Visibility = ShowWhen(!compactRail);

        bool shortViewport = height is > 0 and < 460;
        double gutter = width < 700 ? 16 : 30;
        Mods.UpdateViewport(width, gutter, shortViewport);
        Catalog.UpdateViewport(gutter, shortViewport);
        Settings.UpdateViewport(gutter, shortViewport);
        StatusText.Margin = new Thickness(gutter, shortViewport ? 7 : 10, gutter, shortViewport ? 8 : 11);
    }

    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
