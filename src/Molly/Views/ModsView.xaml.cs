using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Molly.Core.Profiles;
using Molly.Presentation;
using VirtualKey = Windows.System.VirtualKey;

namespace Molly.Views;

public sealed partial class ModsView : UserControl
{
    private MainPage? _owner;
    private bool _syncingProfiles;
    private bool _refreshingList;
    private ProfileModRow[] _visibleMods = [];

    public ModsView()
    {
        InitializeComponent();
    }

    private MainPageViewModel ViewModel => _owner!.ViewModel;
    private ProfileMod? SelectedMod => (ProfileList.SelectedItem as ProfileModRow)?.Mod;

    internal void Initialize(MainPage owner)
    {
        _owner = owner;
        ActiveProfileSelector.ItemsSource = ViewModel.Profiles;
        RefreshProfileView();
    }

    private void ShowCatalog(object sender, RoutedEventArgs e) => _owner!.NavigateToCatalog();

    private ProfileModSort Sort => (ProfileModSort)Math.Max(0, ProfileSortSelector.SelectedIndex);

    private bool CanReorder => Sort == ProfileModSort.LoadOrder && string.IsNullOrWhiteSpace(ProfileSearchInput.Text);

    private void OnProfileSearchChanged(object sender, TextChangedEventArgs e) => RefreshProfileView();

    private void OnProfileSortChanged(object sender, SelectionChangedEventArgs e) => RefreshProfileView();

    private void ClearProfileSearch(object sender, RoutedEventArgs e)
    {
        ProfileSearchInput.Text = string.Empty;
        ProfileSearchInput.Focus(FocusState.Programmatic);
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_refreshingList) _owner?.RefreshControls();
    }

    internal void RefreshProfileView()
    {
        if (_owner is null) return;

        var selectedId = SelectedMod?.Id;
        _visibleMods = ProfileModView.Select(ViewModel.ProfileMods, ProfileSearchInput.Text, Sort)
            .Select(mod => new ProfileModRow(mod, ViewModel.CanRetryModDownload(mod))).ToArray();
        _refreshingList = true;
        try
        {
            ProfileList.ItemsSource = _visibleMods;
            ProfileList.SelectedItem = _visibleMods.FirstOrDefault(row => row.Mod.Id == selectedId);
        }
        finally
        {
            _refreshingList = false;
        }

        _owner.RefreshControls();
    }

    private async void ImportFiles(object sender, RoutedEventArgs e)
    {
        await _owner!.RunAsync(async () =>
        {
            var picker = MainPage.CreatePicker("Import mods", ".pak", ".zip");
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
        await _owner!.RunAsync(() => ViewModel.AddLinkAsync(link), "Molly could not add this link. Check the URL and your mod.io credentials.");

        if (ViewModel.ProfileMods.Count > previousCount)
        {
            ModLinkInput.Text = string.Empty;
        }
    }

    private async void ChangeModVersion(object sender, RoutedEventArgs e)
    {
        if (SelectedMod is not ProfileMod { ModIoId: long modId } current)
        {
            return;
        }

        await _owner!.RunAsync(async () =>
        {
            var (mod, files) = await ViewModel.GetRemoteVersionsAsync(modId);
            if (files.Count == 0)
            {
                _owner!.ViewError = "This mod has no available Windows files.";
                return;
            }

            long? fileId = await _owner!.ChooseRemoteFileAsync(mod, files, "Change version", current.ModIoFileId);
            if (fileId is long selectedFileId)
            {
                await ViewModel.AddRemoteAsync(modId, selectedFileId);
                ProfileList.SelectedItem = _visibleMods.FirstOrDefault(row => row.Mod.Id == current.Id);
            }
        }, "Molly could not change this mod’s version. Check your connection and mod.io credentials.");
    }

    private async void RetryModDownload(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileModRow { CanRetryDownload: true, Mod: var mod } }) return;

        await _owner!.RunAsync(() => ViewModel.RetryModDownloadAsync(mod.Id),
            $"Molly could not download {mod.Name} again.");
    }

    private async void OnModToggled(object sender, RoutedEventArgs e)
    {
        if (_owner is null || _refreshingList
            || sender is not ToggleSwitch { DataContext: ProfileModRow { Mod: var mod } } toggle
            || toggle.IsOn == mod.Enabled)
        {
            return;
        }

        await _owner!.RunAsync(
            () => ViewModel.SetEnabledAsync(mod.Id, toggle.IsOn),
            "Molly could not save the selected mod’s enabled state.");

        if (toggle.DataContext is ProfileModRow row && row.Mod.Id == mod.Id)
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
        if (!CanReorder || SelectedMod is not ProfileMod mod)
        {
            return;
        }

        await _owner!.RunAsync(() => ViewModel.MoveAsync(mod.Id, direction), "Molly could not save the new load order.");

        var moved = _visibleMods.FirstOrDefault(row => row.Mod.Id == mod.Id);
        if (moved is not null)
        {
            ProfileList.SelectedItem = moved;
            ProfileList.ScrollIntoView(moved);
        }
    }

    private async void RemoveMod(object sender, RoutedEventArgs e)
    {
        if (SelectedMod is ProfileMod mod)
        {
            await _owner!.RunAsync(() => ViewModel.RemoveAsync(mod.Id), "Molly could not remove this mod from the profile.");
        }
    }

    private async void OnActiveProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_owner is { CanShowDialog: true }
            && !_syncingProfiles
            && !ViewModel.IsBusy
            && ActiveProfileSelector.SelectedItem is ModProfileOption profile
            && profile.Id != ViewModel.ActiveProfileId)
        {
            await _owner!.RunAsync(() => ViewModel.SelectProfileAsync(profile.Id), "Molly could not switch to that profile.");
        }
    }

    private async void CreateProfile(object sender, RoutedEventArgs e)
    {
        await _owner!.RunAsync(async () =>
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
        if (SelectedMod is not ProfileMod mod)
        {
            return;
        }

        await _owner!.RunAsync(async () =>
        {
            var destination = CreateDestinationProfileSelector();
            if (destination.Items.Count == 0)
            {
                _owner!.ViewError = "Create another profile to copy or move mods.";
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
                    _owner!.ViewError = exception.Message;
                }
            }
        }, move ? "Molly could not move the mod." : "Molly could not copy the mod.");
    }

    private ComboBox CreateDestinationProfileSelector()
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

        return destination;
    }

    private async void ApplyProfile(object sender, RoutedEventArgs e) =>
        await _owner!.RunAsync(async () =>
        {
            try
            {
                await ViewModel.ApplyAsync();
            }
            catch (InvalidDataException exception)
            {
                _owner.ViewError = exception.Message;
            }
        }, "Molly could not apply the profile. Check that DRG is closed and the Steam folder is writable.");

    private async void DisableProfile(object sender, RoutedEventArgs e) =>
        await _owner!.RunAsync(ViewModel.DisableAsync, "Molly could not restore the Steam installation. Check that DRG is closed and try again.");

    private async void ToggleGame(object sender, RoutedEventArgs e)
    {
        bool expectedRunning = ViewModel.IsGameRunning;
        await _owner!.RunAsync(() =>
        {
            ViewModel.RefreshGameState();
            if (ViewModel.IsGameRunning != expectedRunning)
            {
                _owner!.ViewError = ViewModel.IsGameRunning ? "Deep Rock Galactic is already running." : "Deep Rock Galactic has stopped.";
                return Task.CompletedTask;
            }

            return ViewModel.ToggleGameAsync();
        }, expectedRunning
            ? "Molly could not stop Deep Rock Galactic. Close it from the game window."
            : "Molly could not start Deep Rock Galactic. Check that Steam is available.");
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

    internal void RefreshControls(bool busy, bool hasCredentials)
    {
        var mods = ViewModel.ProfileMods;
        int enabledCount = mods.Count(mod => mod.Enabled);
        int selectedIndex = ProfileList.SelectedIndex;
        bool gameActionPending = ViewModel.IsGameActionPending;
        bool running = ViewModel.IsGameRunning;
        bool canChangeInstallation = !busy && ViewModel.HasInstallation && !running && !gameActionPending;

        RefreshGameControls(gameActionPending, running);
        ProfileListHeading.Text = Sort == ProfileModSort.LoadOrder ? "Load order" : "Installed mods";
        ProfileCount.Text = _visibleMods.Length == mods.Count ? $"{enabledCount} enabled" : $"{_visibleMods.Length} of {mods.Count} shown";
        ProfileEmptyState.Visibility = ShowWhen(mods.Count == 0);
        ProfileNoMatchesState.Visibility = ShowWhen(mods.Count > 0 && _visibleMods.Length == 0);

        ApplyButton.IsEnabled = canChangeInstallation && enabledCount > 0;
        DisableButton.IsEnabled = canChangeInstallation && ViewModel.IsApplied;
        LaunchButton.IsEnabled = !busy && ViewModel.HasInstallation && !gameActionPending;
        RefreshProfileControls(busy, hasCredentials, selectedIndex, mods);
    }

    private void RefreshGameControls(bool gameActionPending, bool running)
    {
        AppliedState.Text = ViewModel.IsApplied switch
        {
            false => "No Molly mods installed",
            true when string.IsNullOrEmpty(ViewModel.AppliedProfileName) => "Molly mods installed",
            _ => $"Installed: {ViewModel.AppliedProfileName}",
        };
        ToolTipService.SetToolTip(AppliedState, AppliedState.Text);
        GameActionText.Text = (gameActionPending, running) switch
        {
            (true, true) => "Stopping…",
            (true, false) => "Launching…",
            (false, true) => "Stop game",
            (false, false) => "Launch DRG",
        };
        GameActionIcon.Glyph = running ? "\uE71A" : "\uE768";
        LaunchButton.Style = (Style)Application.Current.Resources[running ? "StopGameButtonStyle" : "MollyButtonStyle"];
        AutomationProperties.SetName(LaunchButton, GameActionText.Text);
    }

    private void RefreshProfileControls(bool busy, bool hasCredentials, int selectedIndex, IReadOnlyList<ProfileMod> mods)
    {
        ActiveProfileSelector.IsEnabled = !busy && ViewModel.Profiles.Count > 0;
        NewProfileButton.IsEnabled = !busy;
        ProfileFileButton.IsEnabled = !busy;
        AddLinkButton.IsEnabled = !busy && hasCredentials;
        ImportButton.IsEnabled = !busy;
        ReviewModUpdatesButton.IsEnabled = !busy && hasCredentials && mods.Any(mod => mod.ModIoId is not null);
        ProfileList.IsEnabled = !busy;
        RemoveModButton.IsEnabled = !busy && selectedIndex >= 0;
        ModVersionButton.IsEnabled = !busy && hasCredentials && SelectedMod is { ModIoId: not null };
        MoveUpButton.IsEnabled = !busy && CanReorder && selectedIndex > 0;
        MoveDownButton.IsEnabled = !busy && CanReorder && selectedIndex >= 0 && selectedIndex < mods.Count - 1;
        TransferModButton.IsEnabled = !busy && selectedIndex >= 0 && ViewModel.Profiles.Count > 1;

        if (!busy) SyncProfileSelector();
    }

    internal void UpdateViewport(double width, double gutter, bool shortViewport)
    {
        WorkspaceHeader.Margin = new Thickness(gutter, shortViewport ? 13 : 25, gutter, shortViewport ? 11 : 22);
        WorkspaceHeader.RowSpacing = shortViewport ? 7 : 12;
        SectionTitle.FontSize = shortViewport ? 27 : 33;
        ProfilePanel.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 8 : 14);
        ProfilePanel.RowSpacing = shortViewport ? 8 : 14;
        ProfileEmptyState.Padding = new Thickness(shortViewport ? 16 : 28);
        SetToolbarLayout(ProfileActions, width < 650);
        SetToolbarLayout(ModActions, width < 630);
        TransferModLabel.Visibility = ShowWhen(width >= 740);
        ReviewModUpdatesLabel.Visibility = ShowWhen(width >= 640);
        bool stackAppliedStatus = width < 1000;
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
}
