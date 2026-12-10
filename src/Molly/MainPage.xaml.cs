using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Presentation;
using VirtualKey = Windows.System.VirtualKey;

namespace Molly;

public sealed partial class MainPage : Page
{
    public MainPageViewModel ViewModel { get; } = new();

    private bool _initialized;
    private bool _pageLoaded;
    private bool _handlingAction;
    private bool _hasSearched;
    private bool _syncingProfiles;
    private DispatcherQueueTimer? _gameStateTimer;
    private string? _viewError;

    public MainPage()
    {
        InitializeComponent();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_pageLoaded)
        {
            return;
        }

        _pageLoaded = true;
        ViewModel.PropertyChanged += OnViewModelChanged;
        ViewModel.ProfileMods.CollectionChanged += OnCollectionChanged;
        ViewModel.Profiles.CollectionChanged += OnCollectionChanged;
        ViewModel.SearchResults.CollectionChanged += OnCollectionChanged;

        UpdateViewport(Shell.ActualWidth, Shell.ActualHeight);
        if (!_initialized)
        {
            _initialized = true;
            SelectSection(WorkspaceSection.Mods);
            await RunAsync(ViewModel.InitializeAsync, "Molly could not read its profiles or Steam installation.");
        }

        if (_pageLoaded)
        {
            ViewModel.RefreshGameState();
            RefreshControls();
            if (_gameStateTimer is null)
            {
                _gameStateTimer = DispatcherQueue.CreateTimer();
                _gameStateTimer.Interval = TimeSpan.FromSeconds(1);
                _gameStateTimer.Tick += OnGameStateTimerTick;
            }

            _gameStateTimer.Start();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_pageLoaded)
        {
            return;
        }

        _pageLoaded = false;
        _gameStateTimer?.Stop();
        ViewModel.StopLobbyReporting();
        ViewModel.PropertyChanged -= OnViewModelChanged;
        ViewModel.ProfileMods.CollectionChanged -= OnCollectionChanged;
        ViewModel.Profiles.CollectionChanged -= OnCollectionChanged;
        ViewModel.SearchResults.CollectionChanged -= OnCollectionChanged;
    }

    private void OnGameStateTimerTick(DispatcherQueueTimer sender, object args) => ViewModel.RefreshGameState();

    private void ShowMods(object sender, RoutedEventArgs e) => SelectSection(WorkspaceSection.Mods);

    private void ShowCatalog(object sender, RoutedEventArgs e)
    {
        SelectSection(WorkspaceSection.Catalog);
        CatalogSearchInput.Focus(FocusState.Programmatic);
    }

    private void ShowSettings(object sender, RoutedEventArgs e) => SelectSection(WorkspaceSection.Settings);

    private async void ChooseGamePak(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var picker = CreatePicker("Select Deep Rock Galactic’s base PAK", ".pak");
            PickFileResult? result = await picker.PickSingleFileAsync();
            if (result is not null)
            {
                await ViewModel.SelectInstallationAsync(result.Path);
            }
        }, "Molly could not open the game PAK. Select FSD-WindowsNoEditor.pak in the Steam installation.");
    }

    private async void ImportFiles(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var picker = CreatePicker("Import mods", ".pak", ".zip");
            IReadOnlyList<PickFileResult> results = await picker.PickMultipleFilesAsync();
            if (results.Count > 0)
            {
                await ViewModel.ImportLocalAsync(results.Select(result => result.Path));
            }
        }, "Molly could not import the selected files. Check that they are readable PAK or ZIP files.");
    }

    private async void AddModLink(object sender, RoutedEventArgs e) => await AddLinkAsync();

    private async void OnModLinkKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await AddLinkAsync();
        }
    }

    private async Task AddLinkAsync()
    {
        string link = ModLinkInput.Text.Trim();
        if (link.Length == 0)
        {
            ModLinkInput.Focus(FocusState.Programmatic);
            return;
        }

        int previousCount = ViewModel.ProfileMods.Count;
        await RunAsync(() => ViewModel.AddLinkAsync(link), "Molly could not add this link. Check the URL and your mod.io credentials.");

        if (ViewModel.ProfileMods.Count > previousCount)
        {
            ModLinkInput.Text = string.Empty;
        }
    }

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
        _hasSearched = true;
        await RunAsync(
            () => ViewModel.SearchAsync(CatalogSearchInput.Text.Trim()),
            "Molly could not search mod.io. Check your connection and credentials, then try again.");
    }

    private async void AddCatalogMod(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ModIoMod mod })
        {
            await RunAsync(async () =>
            {
                IReadOnlyList<ModIoFile> files = await ViewModel.GetRemoteFilesAsync(mod.Id);
                if (files.Count == 0)
                {
                    _viewError = "This mod has no available Windows files.";
                    return;
                }

                long? fileId = await ChooseRemoteFileAsync(mod, files, "Add selected file");
                if (fileId is long selectedFileId)
                {
                    await ViewModel.AddRemoteAsync(mod.Id, selectedFileId);
                }
            }, "Molly could not retrieve or download this mod’s files. Check your connection and mod.io credentials.");
        }
    }

    private async void ChangeModVersion(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is not ProfileMod { ModIoId: long modId } current)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var (mod, files) = await ViewModel.GetRemoteVersionsAsync(modId);
            if (files.Count == 0)
            {
                _viewError = "This mod has no available Windows files.";
                return;
            }

            long? fileId = await ChooseRemoteFileAsync(mod, files, "Change version", current.ModIoFileId);
            if (fileId is long selectedFileId)
            {
                await ViewModel.AddRemoteAsync(modId, selectedFileId);
                ProfileList.SelectedItem = ViewModel.ProfileMods.FirstOrDefault(entry => entry.Id == current.Id);
            }
        }, "Molly could not change this mod’s version. Check your connection and mod.io credentials.");
    }

    private async Task<long?> ChooseRemoteFileAsync(ModIoMod mod, IReadOnlyList<ModIoFile> files,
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

    private async void OnModToggled(object sender, RoutedEventArgs e)
    {
        if (!_initialized
            || sender is not ToggleSwitch { DataContext: ProfileMod mod } toggle
            || toggle.IsOn == mod.Enabled)
        {
            return;
        }

        await RunAsync(
            () => ViewModel.SetEnabledAsync(mod.Id, toggle.IsOn),
            "Molly could not save the selected mod’s enabled state.");

        if (toggle.DataContext is ProfileMod current && current.Id == mod.Id)
        {
            var updated = ViewModel.ProfileMods.FirstOrDefault(entry => entry.Id == mod.Id);
            if (updated is not null && toggle.IsOn != updated.Enabled)
            {
                toggle.Toggled -= OnModToggled;
                toggle.IsOn = updated.Enabled;
                toggle.Toggled += OnModToggled;
            }
        }
    }

    private async void MoveModUp(object sender, RoutedEventArgs e) => await MoveSelectedModAsync(-1);

    private async void MoveModDown(object sender, RoutedEventArgs e) => await MoveSelectedModAsync(1);

    private async Task MoveSelectedModAsync(int direction)
    {
        if (ProfileList.SelectedItem is not ProfileMod mod)
        {
            return;
        }

        await RunAsync(() => ViewModel.MoveAsync(mod.Id, direction), "Molly could not save the new load order.");

        var moved = ViewModel.ProfileMods.FirstOrDefault(entry => entry.Id == mod.Id);
        if (moved is not null)
        {
            ProfileList.SelectedItem = moved;
            ProfileList.ScrollIntoView(moved);
        }
    }

    private async void RemoveMod(object sender, RoutedEventArgs e)
    {
        if (ProfileList.SelectedItem is ProfileMod mod)
        {
            await RunAsync(() => ViewModel.RemoveAsync(mod.Id), "Molly could not remove this mod from the profile.");
        }
    }

    private async void OnActiveProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized
            && !_syncingProfiles
            && !_handlingAction
            && !ViewModel.IsBusy
            && ActiveProfileSelector.SelectedItem is ModProfileOption profile
            && profile.Id != ViewModel.ActiveProfileId)
        {
            await RunAsync(() => ViewModel.SelectProfileAsync(profile.Id), "Molly could not switch to that profile.");
        }
    }

    private async void CreateProfile(object sender, RoutedEventArgs e)
    {
        await RunAsync(async () =>
        {
            var nameInput = new TextBox
            {
                Header = "Profile name",
                PlaceholderText = "Enter a name",
                MaxLength = 64,
            };
            var copyMods = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = $"Start with the mods from {ViewModel.ActiveProfileName}",
                    TextWrapping = TextWrapping.Wrap,
                },
                Visibility = ShowWhen(ViewModel.ProfileMods.Count > 0),
            };
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(nameInput);
            content.Children.Add(copyMods);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "New profile",
                Content = content,
                PrimaryButtonText = "Create profile",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
            };
            nameInput.TextChanged += (_, _) =>
            {
                string requestedName = nameInput.Text.Trim();
                bool nameInUse = ViewModel.Profiles.Any(profile =>
                    string.Equals(profile.Name, requestedName, StringComparison.OrdinalIgnoreCase));
                nameInput.Description = nameInUse ? "A profile with that name already exists." : null;
                dialog.IsPrimaryButtonEnabled = requestedName.Length > 0 && !nameInUse;
            };
            dialog.Opened += (_, _) => nameInput.Focus(FocusState.Programmatic);

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await ViewModel.CreateProfileAsync(nameInput.Text.Trim(), copyMods.IsChecked == true);
            }
        }, "Molly could not create the profile.");
    }

    private async void CopyModToProfile(object sender, RoutedEventArgs e) => await TransferSelectedModAsync(move: false);

    private async void MoveModToProfile(object sender, RoutedEventArgs e) => await TransferSelectedModAsync(move: true);

    private async Task TransferSelectedModAsync(bool move)
    {
        if (ProfileList.SelectedItem is not ProfileMod mod)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var destination = new ComboBox
            {
                Header = "Destination profile",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = "Choose a profile",
            };
            foreach (ModProfileOption option in ViewModel.Profiles)
            {
                if (option.Id != ViewModel.ActiveProfileId)
                {
                    destination.Items.Add(new ComboBoxItem { Content = option.Name, Tag = option.Id });
                }
            }

            if (destination.Items.Count == 0)
            {
                _viewError = "Create another profile to copy or move mods.";
                return;
            }

            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = mod.Name,
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(destination);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = move ? "Move mod" : "Copy mod",
                Content = content,
                PrimaryButtonText = move ? "Move mod" : "Copy mod",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = false,
            };
            destination.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = destination.SelectedIndex >= 0;

            if (await dialog.ShowAsync() == ContentDialogResult.Primary
                && destination.SelectedItem is ComboBoxItem { Tag: Guid destinationId })
            {
                try
                {
                    await ViewModel.TransferModsAsync(new[] { mod.Id }, destinationId, move);
                }
                catch (InvalidOperationException exception)
                {
                    _viewError = exception.Message;
                }
            }
        }, move ? "Molly could not move the mod." : "Molly could not copy the mod.");
    }

    private async void SaveOAuth(object sender, RoutedEventArgs e) =>
        await SaveCredentialAsync(ModIoCredentialKind.OAuthToken, OAuthInput);

    private async void SaveApiKey(object sender, RoutedEventArgs e) =>
        await SaveCredentialAsync(ModIoCredentialKind.ApiKey, ApiKeyInput);

    private async Task SaveCredentialAsync(ModIoCredentialKind kind, PasswordBox input)
    {
        string value = input.Password.Trim();
        input.Password = string.Empty;
        if (value.Length > 0)
        {
            await RunAsync(() => ViewModel.SaveCredentialAsync(kind, value), "Molly could not save this credential.");
        }
    }

    private async void RemoveOAuth(object sender, RoutedEventArgs e) =>
        await RunAsync(() => ViewModel.RemoveCredentialAsync(ModIoCredentialKind.OAuthToken), "Molly could not remove the OAuth token.");

    private async void RemoveApiKey(object sender, RoutedEventArgs e) =>
        await RunAsync(() => ViewModel.RemoveCredentialAsync(ModIoCredentialKind.ApiKey), "Molly could not remove the API key.");

    private async void ApplyProfile(object sender, RoutedEventArgs e) =>
        await RunAsync(ViewModel.ApplyAsync, "Molly could not apply the profile. Check that DRG is closed and the Steam folder is writable.");

    private async void DisableProfile(object sender, RoutedEventArgs e) =>
        await RunAsync(ViewModel.DisableAsync, "Molly could not restore the Steam installation. Check that DRG is closed and try again.");

    private async void ToggleGame(object sender, RoutedEventArgs e)
    {
        bool expectedRunning = ViewModel.IsGameRunning;
        await RunAsync(() =>
        {
            ViewModel.RefreshGameState();
            if (ViewModel.IsGameRunning != expectedRunning)
            {
                _viewError = ViewModel.IsGameRunning ? "Deep Rock Galactic is already running." : "Deep Rock Galactic has stopped.";
                return Task.CompletedTask;
            }

            return ViewModel.ToggleGameAsync();
        }, expectedRunning
            ? "Molly could not stop Deep Rock Galactic. Close it from the game window."
            : "Molly could not start Deep Rock Galactic. Check that Steam is available.");
    }

    private static FileOpenPicker CreatePicker(string title, params string[] fileTypes)
    {
        Window owner = App.MainWindow ?? throw new InvalidOperationException("The Molly window is unavailable.");
        var picker = new FileOpenPicker(owner.AppWindow.Id) { Title = title };
        foreach (string fileType in fileTypes)
        {
            picker.FileTypeFilter.Add(fileType);
        }

        return picker;
    }

    private async Task RunAsync(Func<Task> action, string error)
    {
        if (_handlingAction || ViewModel.IsBusy)
        {
            return;
        }

        _handlingAction = true;
        _viewError = null;
        RefreshControls();

        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            _viewError = "Action canceled.";
        }
        catch (Exception)
        {
            _viewError = error;
        }
        finally
        {
            _handlingAction = false;
            RefreshControls();
        }
    }

    private void SelectSection(WorkspaceSection section)
    {
        ModsNavigation.IsChecked = section == WorkspaceSection.Mods;
        CatalogNavigation.IsChecked = section == WorkspaceSection.Catalog;
        SettingsNavigation.IsChecked = section == WorkspaceSection.Settings;

        ProfilePanel.Visibility = ShowWhen(section == WorkspaceSection.Mods);
        CatalogPanel.Visibility = ShowWhen(section == WorkspaceSection.Catalog);
        SettingsPanel.Visibility = ShowWhen(section == WorkspaceSection.Settings);
        ProfileActions.Visibility = ProfilePanel.Visibility;
        ProfileHeadline.Visibility = ProfilePanel.Visibility;
        SectionTitle.Text = section switch
        {
            WorkspaceSection.Mods => "Mods",
            WorkspaceSection.Catalog => "Browse mod.io",
            _ => "Settings"
        };
        RefreshControls();
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshControls();

    private void OnCredentialChanged(object sender, RoutedEventArgs e) => RefreshControls();

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e) => RefreshOnDispatcher();

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshOnDispatcher();

    private void RefreshOnDispatcher()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            RefreshControls();
        }
        else
        {
            _ = DispatcherQueue.TryEnqueue(RefreshControls);
        }
    }

    private void RefreshControls()
    {
        if (!_initialized || !_pageLoaded)
        {
            return;
        }

        bool busy = _handlingAction || ViewModel.IsBusy;
        bool hasCredentials = ViewModel.HasOAuthToken || ViewModel.HasApiKey;
        int enabledCount = ViewModel.ProfileMods.Count(mod => mod.Enabled);
        int selectedIndex = ProfileList.SelectedIndex;

        bool gameActionPending = ViewModel.IsGameActionPending;
        bool running = ViewModel.IsGameRunning;
        SteamState.Text = !ViewModel.HasInstallation
            ? "Choose the game path"
            : running ? "Game running" : "Ready";
        AppliedState.Text = !ViewModel.IsApplied
            ? "No Molly mods installed"
            : string.IsNullOrEmpty(ViewModel.AppliedProfileName)
                ? "Molly mods installed"
                : $"Installed: {ViewModel.AppliedProfileName}";
        ToolTipService.SetToolTip(AppliedState, AppliedState.Text);
        GameActionText.Text = gameActionPending
            ? running ? "Stopping…" : "Launching…"
            : running ? "Stop game" : "Launch DRG";
        GameActionIcon.Glyph = running ? "\uE71A" : "\uE768";
        LaunchButton.Style = running ? (Style)Resources["StopGameButtonStyle"] : null;
        AutomationProperties.SetName(LaunchButton, GameActionText.Text);
        ProfileCount.Text = $"{enabledCount} enabled";
        ProfileEmptyState.Visibility = ShowWhen(ViewModel.ProfileMods.Count == 0);
        CatalogEmptyState.Visibility = ShowWhen(ViewModel.SearchResults.Count == 0);
        CatalogCredentialsButton.Visibility = ShowWhen(!hasCredentials);

        CatalogEmptyTitle.Text = !hasCredentials ? "Connect to mod.io" : _hasSearched ? "No results to display" : "Find a mod";
        CatalogEmptyText.Text = !hasCredentials
            ? "Save a read-only OAuth token or an API key to browse Deep Rock Galactic mods."
            : _hasSearched ? "Try a different search, or clear the search field to browse." : "Search by name, or run an empty search to browse.";

        SettingsInstallationPath.Text = ViewModel.HasInstallation
            ? ViewModel.InstallationPath
            : "Select FSD-WindowsNoEditor.pak from the game’s Content\\Paks folder.";
        OAuthState.Text = ViewModel.HasOAuthToken ? "Token saved" : "No token saved";
        ApiKeyState.Text = ViewModel.HasApiKey ? "API key saved" : "No API key saved";

        bool canChangeInstallation = !busy && ViewModel.HasInstallation && !running && !gameActionPending;
        ApplyButton.IsEnabled = canChangeInstallation && enabledCount > 0;
        DisableButton.IsEnabled = canChangeInstallation && ViewModel.IsApplied;
        LaunchButton.IsEnabled = !busy && ViewModel.HasInstallation && !gameActionPending;
        ActiveProfileSelector.IsEnabled = !busy && ViewModel.Profiles.Count > 0;
        NewProfileButton.IsEnabled = !busy;
        ChoosePakButton.IsEnabled = !busy;
        AddLinkButton.IsEnabled = !busy && hasCredentials;
        ImportButton.IsEnabled = !busy;
        SearchButton.IsEnabled = !busy && hasCredentials;
        ProfileList.IsEnabled = !busy;
        CatalogList.IsEnabled = !busy;
        RemoveModButton.IsEnabled = !busy && selectedIndex >= 0;
        ModVersionButton.IsEnabled = !busy && hasCredentials && ProfileList.SelectedItem is ProfileMod { ModIoId: not null };
        MoveUpButton.IsEnabled = !busy && selectedIndex > 0;
        MoveDownButton.IsEnabled = !busy && selectedIndex >= 0 && selectedIndex < ViewModel.ProfileMods.Count - 1;
        TransferModButton.IsEnabled = !busy && selectedIndex >= 0 && ViewModel.Profiles.Count > 1;
        SaveOAuthButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(OAuthInput.Password);
        SaveApiKeyButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(ApiKeyInput.Password);
        RemoveOAuthButton.IsEnabled = !busy && ViewModel.HasOAuthToken;
        RemoveApiKeyButton.IsEnabled = !busy && ViewModel.HasApiKey;

        WorkProgress.Visibility = ShowWhen(busy);
        WorkProgress.IsIndeterminate = busy;
        StatusText.Text = _viewError ?? ViewModel.Status;
        StatusText.Style = (Style)Resources[_viewError is null ? "SecondaryTextStyle" : "ErrorTextStyle"];

        if (!busy)
        {
            SyncProfileSelector();
        }
    }

    private void SyncProfileSelector()
    {
        ModProfileOption? active = ViewModel.Profiles.FirstOrDefault(profile => profile.Id == ViewModel.ActiveProfileId);
        if (ReferenceEquals(ActiveProfileSelector.SelectedItem, active))
        {
            return;
        }

        _syncingProfiles = true;
        try
        {
            ActiveProfileSelector.SelectedItem = active;
        }
        finally
        {
            _syncingProfiles = false;
        }
    }

    private void OnShellSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_initialized)
        {
            UpdateViewport(e.NewSize.Width, e.NewSize.Height);
        }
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
        WorkspaceHeader.Margin = new Thickness(gutter, shortViewport ? 13 : 25, gutter, shortViewport ? 11 : 22);
        WorkspaceHeader.RowSpacing = shortViewport ? 7 : 12;
        SectionTitle.FontSize = shortViewport ? 27 : 33;
        ContentArea.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 8 : 14);
        StatusText.Margin = new Thickness(gutter, shortViewport ? 7 : 10, gutter, shortViewport ? 8 : 11);
        ProfilePanel.RowSpacing = shortViewport ? 8 : 14;
        ProfileEmptyState.Padding = new Thickness(shortViewport ? 16 : 28);
        CatalogEmptyState.Padding = ProfileEmptyState.Padding;

        SetToolbarLayout(ProfileActions, width < 650);
        SetToolbarLayout(ModActions, width < 630);
        TransferModLabel.Visibility = ShowWhen(width >= 740);
        bool stackAppliedStatus = width < 970;
        Grid.SetRow(AppliedState, stackAppliedStatus ? 1 : 0);
        Grid.SetColumn(AppliedState, stackAppliedStatus ? 0 : 2);
        Grid.SetColumnSpan(AppliedState, stackAppliedStatus ? 3 : 1);
        ProfileHeadline.RowSpacing = shortViewport ? 4 : 7;
        Grid.SetRow(ImportButton, width < 510 ? 1 : 0);
        Grid.SetColumn(ImportButton, width < 510 ? 0 : 2);
    }

    private static void SetToolbarLayout(FrameworkElement toolbar, bool stack)
    {
        Grid.SetRow(toolbar, stack ? 1 : 0);
        Grid.SetColumn(toolbar, stack ? 0 : 1);
        Grid.SetColumnSpan(toolbar, stack ? 2 : 1);
        toolbar.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Right;
    }

    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private enum WorkspaceSection
    {
        Mods,
        Catalog,
        Settings
    }
}
