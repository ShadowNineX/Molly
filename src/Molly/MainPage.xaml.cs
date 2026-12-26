using System.ComponentModel;
using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.Windows.Storage.Pickers;
using Molly.Core;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Presentation;

namespace Molly;

public sealed partial class MainPage : Page
{
    private bool _pageLoaded;
    private bool _handlingAction;
    private Version? _previousVersion;
    private DispatcherQueueTimer? _gameStateTimer;
    private UserControl? _activeSection;

    internal MainPage(MainPageViewModel model, AppUpdateInstaller installer)
    {
        ViewModel = model;
        InitializeComponent();
        Mods.Initialize(this);
        Catalog.Initialize(this);
        Settings.Initialize(this, installer);
    }

    public MainPageViewModel ViewModel { get; }
    internal TitleBar WindowTitleBar => AppTitleBar;

    internal string? ViewError { get; set; }
    internal bool CanShowDialog => _pageLoaded && ViewModel.IsInitialized && !_handlingAction && !ViewModel.IsBusy;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_pageLoaded) return;

        _pageLoaded = true;
        if (PortableUninstaller.Requested)
        {
            StartupProgress.Visibility = Visibility.Collapsed;
            await Settings.PromptForUninstallAsync();
            Application.Current.Exit();
            return;
        }

        Settings.SetRegistrationStatus(PortableUninstaller.Register(out _previousVersion));
        ViewModel.PropertyChanged += OnViewModelChanged;
        if (App.MainWindow is { } window) window.Activated += OnWindowActivated;
        UpdateViewport(Shell.ActualWidth, Shell.ActualHeight);
        await StartPageAsync();
    }

    private async void RetryProfiles(object sender, RoutedEventArgs e) => await StartPageAsync();

    private async Task StartPageAsync()
    {
        if (ViewModel.IsBusy) return;
        if (!ViewModel.IsInitialized)
        {
            ViewError = null;
            ProfileRecovery.Visibility = Visibility.Collapsed;
            try
            {
                await ViewModel.InitializeAsync(_previousVersion);
            }
            catch (Exception exception)
            {
                ViewError = "Editing is paused to protect your saved profiles and settings.";
                RecoveryHint.Text = exception is InvalidDataException
                    ? "Back up profiles.json and settings.json, then repair the damaged file or restore a working copy in this folder."
                    : "Check that you can read this folder and close any program using the profiles or settings file.";
                ProfileFolder.Text = MainPageViewModel.DataDirectory;
                ProfileRecovery.Visibility = Visibility.Visible;
                RefreshControls();
                RetryProfilesButton.Focus(FocusState.Programmatic);
                return;
            }

            TitleNavigation.Visibility = Visibility.Visible;
            Workspace.Visibility = Visibility.Visible;
            NavigateToMods();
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

        UpdateGameTimer();
        _ = Settings.CheckAppUpdateOnStartupAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_pageLoaded) return;

        _pageLoaded = false;
        _gameStateTimer?.Stop();
        ViewModel.StopWatchingGame();
        if (App.MainWindow is { } window) window.Activated -= OnWindowActivated;
        ViewModel.PropertyChanged -= OnViewModelChanged;
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated && ViewModel.IsInitialized)
            ViewModel.RefreshGameState();
    }

    private void UpdateGameTimer()
    {
        // Steam launch is asynchronous. Once the request settles, Windows signals process exit.
        if (_pageLoaded && ViewModel.IsGameActionPending) _gameStateTimer?.Start();
        else _gameStateTimer?.Stop();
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
        bool animate = _activeSection is not null && !ReferenceEquals(_activeSection, section) &&
            new Windows.UI.ViewManagement.UISettings().AnimationsEnabled;
        _activeSection = section;
        ModsNavigation.IsChecked = ReferenceEquals(section, Mods);
        CatalogNavigation.IsChecked = ReferenceEquals(section, Catalog);
        SettingsNavigation.IsChecked = ReferenceEquals(section, Settings);
        Mods.Visibility = ShowWhen(ModsNavigation.IsChecked == true);
        Catalog.Visibility = ShowWhen(CatalogNavigation.IsChecked == true);
        Settings.Visibility = ShowWhen(SettingsNavigation.IsChecked == true);
        if (animate) AnimateSection(section);
        RefreshControls();
    }

    private static void AnimateSection(UserControl section)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(section, true);
        var visual = ElementCompositionPreview.GetElementVisual(section);
        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.7f), new Vector2(0.3f, 1f));
        var duration = TimeSpan.FromMilliseconds(165);

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = nameof(visual.Opacity);
        fade.Duration = duration;
        fade.InsertKeyFrame(0, 0.76f);
        fade.InsertKeyFrame(1, 1, easing);

        var slide = compositor.CreateVector3KeyFrameAnimation();
        slide.Target = "Translation";
        slide.Duration = duration;
        slide.InsertKeyFrame(0, new Vector3(8, 0, 0));
        slide.InsertKeyFrame(1, Vector3.Zero, easing);

        var animations = compositor.CreateAnimationGroup();
        animations.Add(fade);
        animations.Add(slide);
        visual.StartAnimationGroup(animations);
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

            choices.Items.Add(new ComboBoxItem
            {
                Content = FormatFileOption(file, file.Id == pinnedFileId, isLatest),
                Tag = file.Id
            });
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

    private static string FormatFileOption(ModIoFile file, bool isPinned, bool isLatest)
    {
        var label = new List<string>();
        if (!string.IsNullOrWhiteSpace(file.Version)) label.Add(file.Version);

        label.Add(file.Name);
        if (file.Size is long size && size >= 0) label.Add(FormatFileSize(size));
        if (isPinned) label.Add("In profile");
        if (isLatest) label.Add("Latest release");
        return string.Join(" · ", label);
    }

    internal static string FormatFileSize(long bytes) => bytes switch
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
        if (!CanShowDialog)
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
        catch (ModIoException exception)
        {
            ViewError = exception.Message;
        }
        catch (Exception exception) when (exception is ProfileLibraryChangedException or AppSettingsChangedException)
        {
            ViewError = exception.Message;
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
        if (e.PropertyName == nameof(MainPageViewModel.IsGameActionPending)) UpdateGameTimer();
        RefreshOnDispatcher(e.PropertyName is nameof(MainPageViewModel.ProfileMods) or
            nameof(MainPageViewModel.DownloadFailureVersion));
    }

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
        if (!_pageLoaded) return;

        bool busy = _handlingAction || ViewModel.IsBusy;
        if (ViewModel.IsInitialized)
        {
            bool hasCredentials = ViewModel.HasOAuthToken || ViewModel.HasApiKey;
            Mods.RefreshControls(busy, hasCredentials);
            Catalog.RefreshControls(busy, hasCredentials);
            Settings.RefreshControls(busy);
        }
        StartupProgress.IsActive = !ViewModel.IsInitialized && busy;
        WorkProgress.Visibility = ShowWhen(ViewModel.IsInitialized && busy);
        WorkProgress.IsIndeterminate = ViewModel.IsInitialized && busy;
        StatusText.Text = ViewError ?? ViewModel.Status;
        StatusText.Style = (Style)Application.Current.Resources[ViewError is null ? "SecondaryTextStyle" : "ErrorTextStyle"];
    }

    private void OnShellSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_pageLoaded) UpdateViewport(e.NewSize.Width, e.NewSize.Height);
    }

    private void OnTitleNavigationSizeChanged(object sender, SizeChangedEventArgs e) =>
        _ = DispatcherQueue.TryEnqueue(CenterTitleNavigation);

    private void CenterTitleNavigation()
    {
        double hostWidth = TitleNavigationHost.ActualWidth;
        double navigationWidth = TitleNavigation.ActualWidth;
        if (XamlRoot is null || hostWidth <= 0 || navigationWidth <= 0) return;

        double hostStart = TitleNavigationHost.TransformToVisual(Shell).TransformPoint(default).X;
        double offset = Shell.ActualWidth / 2 - (hostStart + hostWidth / 2);
        double room = Math.Max(0, (hostWidth - navigationWidth) / 2);
        offset = Math.Clamp(offset, -room, room);

        // Center against the window while keeping the buttons within the title bar's content area.
        var margin = new Thickness(Math.Max(0, 2 * offset), 0, Math.Max(0, -2 * offset), 0);
        if (TitleNavigation.Margin != margin)
        {
            TitleNavigation.Margin = margin;
        }
    }

    internal static void ApplySectionLayout(TextBlock title, FrameworkElement content, double gutter, bool shortViewport)
    {
        title.Margin = new Thickness(gutter, shortViewport ? 13 : 25, gutter, shortViewport ? 11 : 22);
        title.FontSize = shortViewport ? 27 : 33;
        content.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 8 : 14);
    }

    private void UpdateViewport(double width, double height)
    {
        var navigationLabels = ShowWhen(width >= 560);
        ModsNavigationLabel.Visibility = navigationLabels;
        CatalogNavigationLabel.Visibility = navigationLabels;
        SettingsNavigationLabel.Visibility = navigationLabels;
        AppTitleBar.Subtitle = width >= 680 ? "Deep Rock Galactic" : string.Empty;

        bool shortViewport = height is > 0 and < 460;
        double gutter = width < 700 ? 16 : 30;
        Mods.UpdateViewport(width, gutter, shortViewport);
        Catalog.UpdateViewport(width, gutter, shortViewport);
        Settings.UpdateViewport(gutter, shortViewport);
        StatusText.Margin = new Thickness(gutter, shortViewport ? 7 : 10, gutter, shortViewport ? 8 : 11);
    }

    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
