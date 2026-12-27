using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.Windows.Storage.Pickers;
using Molly.Core.Profiles;
using Molly.Presentation;
using VirtualKey = Windows.System.VirtualKey;
using VirtualKeyModifiers = Windows.System.VirtualKeyModifiers;

namespace Molly.Views;

public sealed partial class ModsView : UserControl
{
    private MainPage? _owner;
    private bool _syncingProfiles;
    private bool _refreshingList;
    private Guid _selectionProfileId;
    private ProfileModRow[] _visibleMods = [];

    public ModsView()
    {
        InitializeComponent();
        var find = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
        find.Invoked += (_, args) =>
        {
            if (Visibility != Visibility.Visible) return;
            ProfileSearchInput.Focus(FocusState.Programmatic);
            ProfileSearchInput.SelectAll();
            args.Handled = true;
        };
        KeyboardAccelerators.Add(find);
    }

    private MainPageViewModel ViewModel => _owner!.ViewModel;

    internal void Initialize(MainPage owner)
    {
        _owner = owner;
        ActiveProfileSelector.ItemsSource = ViewModel.Profiles;
        RefreshProfileView();
    }

    private void ShowCatalog(object sender, RoutedEventArgs e)
    {
        AddModsFlyout.Hide();
        _owner!.NavigateToCatalog();
    }

    private ProfileModSort Sort => (ProfileModSort)Math.Max(0, ProfileSortSelector.SelectedIndex);

    private bool CanReorder => Sort == ProfileModSort.LoadOrder && string.IsNullOrWhiteSpace(ProfileSearchInput.Text);

    private void OnProfileSearchChanged(object sender, TextChangedEventArgs e) => RefreshProfileView();

    private void OnProfileSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || ProfileSearchInput.Text.Length == 0) return;
        ProfileSearchInput.Text = string.Empty;
        e.Handled = true;
    }

    private void OnProfileSortChanged(object sender, SelectionChangedEventArgs e) => RefreshProfileView();

    private void ClearProfileSearch(object sender, RoutedEventArgs e)
    {
        ProfileSearchInput.Text = string.Empty;
        ProfileSearchInput.Focus(FocusState.Programmatic);
    }

    internal void RefreshProfileView()
    {
        if (_owner is null) return;

        bool sameProfile = _selectionProfileId == ViewModel.ActiveProfileId;
        var selectedIds = sameProfile
            ? ProfileList.SelectedItems.Cast<ProfileModRow>().Select(row => row.Mod.Id).ToHashSet()
            : [];
        _selectionProfileId = ViewModel.ActiveProfileId;
        if (!sameProfile && ProfileSearchInput.Text.Length > 0) ProfileSearchInput.Text = string.Empty;
        var mods = ViewModel.ProfileMods;
        var dependencies = mods.Where(mod => mod.ModIoId is not null).ToLookup(mod => mod.ModIoId!.Value);
        _visibleMods = mods.MatchingName(ProfileSearchInput.Text).SortBy(Sort)
            .Select(mod => ViewModel.CreateModRow(mod, DescribeRequirements(mod, dependencies))).ToArray();
        _refreshingList = true;
        try
        {
            ProfileList.ItemsSource = _visibleMods;
            foreach (var row in _visibleMods.Where(row => selectedIds.Contains(row.Mod.Id)))
            {
                ProfileList.SelectedItems.Add(row);
            }
        }
        finally
        {
            _refreshingList = false;
        }

        _owner.RefreshControls();
    }

    private static string? DescribeRequirements(ProfileMod mod, ILookup<long, ProfileMod> dependencies)
    {
        if (mod.RequiredModIoIds is not { Length: > 0 } ids) return null;

        var names = ids.Distinct().Select(id => dependencies[id].SortBy(ProfileModSort.EnabledFirst).FirstOrDefault() switch
        {
            { Enabled: true } required => required.Name,
            { } required => $"{required.Name} (disabled)",
            _ => $"mod.io #{id} (missing)",
        });
        return "Requires " + string.Join(" · ", names);
    }

    private void OnModRowSizeChanged(object sender, SizeChangedEventArgs e) =>
        VisualStateManager.GoToState((UserControl)sender, e.NewSize.Width < 550 ? "CompactRow" : "WideRow", false);

    private void ShowModActions(object sender, RoutedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } ||
            sender is not Button { DataContext: ProfileModRow row } button) return;

        CreateModMenu(row).ShowAt(button);
    }

    private void ShowModContextMenu(object sender, ContextRequestedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } ||
            sender is not FrameworkElement { DataContext: ProfileModRow row } element) return;

        e.Handled = true;
        var options = new FlyoutShowOptions { Placement = FlyoutPlacementMode.Bottom, ShowMode = FlyoutShowMode.Standard };
        if (e.TryGetPosition(element, out var position)) options.Position = position;
        CreateModMenu(row).ShowAt(element, options);
    }

    private MenuFlyout CreateModMenu(ProfileModRow row)
    {
        var mod = row.Mod;
        int index = Array.IndexOf(_visibleMods, row);
        bool canTransfer = ViewModel.Profiles.Count > 1;
        var menu = new MenuFlyout();
        AddAction(mod.Enabled ? "Disable mod" : "Enable mod", mod.Enabled ? "\uE711" : "\uE73E",
            () => SetModEnabledAsync(mod, !mod.Enabled));
        if (row.CanRetryDownload)
        {
            AddAction("Retry download", "\uE72C", () => RetryModDownloadAsync(mod));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        AddAction("Move up", "\uE74A", () => MoveModAsync(mod, -1), CanReorder && index > 0);
        AddAction("Move down", "\uE74B", () => MoveModAsync(mod, 1),
            CanReorder && index >= 0 && index < _visibleMods.Length - 1);
        menu.Items.Add(new MenuFlyoutSeparator());
        AddAction("Change version…", "\uE81C", () => ChangeModVersionAsync(mod),
            mod.ModIoId is not null && (ViewModel.HasApiKey || ViewModel.HasOAuthToken));
        AddAction("Copy to profile…", "\uE8C8", () => TransferModAsync(mod, move: false), canTransfer);
        AddAction("Move to profile…", "\uE8DE", () => TransferModAsync(mod, move: true), canTransfer);
        menu.Items.Add(new MenuFlyoutSeparator());
        AddAction("Remove from profile…", "\uE74D", () => RemoveModsAsync([mod]));
        return menu;

        void AddAction(string label, string glyph, Func<Task> action, bool enabled = true)
        {
            var item = new MenuFlyoutItem
            {
                Text = label,
                Icon = new FontIcon { Glyph = glyph },
                IsEnabled = enabled,
            };
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
    }

    private async void ImportFiles(object sender, RoutedEventArgs e)
    {
        AddModsFlyout.Hide();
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

    private void OnModLinksChanged(object sender, TextChangedEventArgs e)
    {
        if (_owner is null) return;

        ModLinksError.Visibility = Visibility.Collapsed;
        AddLinksButton.IsEnabled = ModLinksInput.IsEnabled && !string.IsNullOrWhiteSpace(ModLinksInput.Text);
    }

    private async void AddModLinks(object sender, RoutedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } owner || !AddLinksButton.IsEnabled) return;

        IReadOnlyList<SharedModListEntry> entries;
        try
        {
            entries = await ModListExchange.ReadTextAsync(ModLinksInput.Text);
            if (entries.Count == 0) throw new InvalidDataException("Paste at least one mod.io link.");
            if (entries.Any(entry => entry.ArchiveFileName is not null))
            {
                throw new InvalidDataException("Use Import mod list in Manage profile for lists with local archives.");
            }
        }
        catch (InvalidDataException exception)
        {
            ModLinksError.Text = exception.Message;
            ModLinksError.Visibility = Visibility.Visible;
            return;
        }

        AddModsFlyout.Hide();
        await owner.RunAsync(async () =>
        {
            try
            {
                if (entries.Count == 1 && entries[0].ModIoUrl is { } url)
                {
                    await ViewModel.AddLinkAsync(url);
                }
                else
                {
                    await ViewModel.ImportModListAsync(entries, new Dictionary<int, string>());
                }

                ModLinksInput.Text = string.Empty;
            }
            catch (InvalidDataException exception)
            {
                owner.ViewError = exception.Message;
            }
        }, "Molly could not add these mods. Check your mod.io connection.");
    }

    private async Task ChangeModVersionAsync(ProfileMod current)
    {
        if (current.ModIoId is not long modId)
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
            }
        }, "Molly could not change this mod’s version. Check your connection and mod.io credentials.");
    }

    private async void RetryModDownload(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProfileModRow { CanRetryDownload: true, Mod: var mod } }) return;

        await RetryModDownloadAsync(mod);
    }

    private Task RetryModDownloadAsync(ProfileMod mod) =>
        _owner!.RunAsync(() => ViewModel.RetryModDownloadAsync(mod.Id), $"Molly could not download {mod.Name} again.");

    private async void OnModToggled(object sender, RoutedEventArgs e)
    {
        if (_owner is null || _refreshingList
            || sender is not ToggleSwitch { DataContext: ProfileModRow { Mod: var mod } } toggle
            || toggle.IsOn == mod.Enabled)
        {
            return;
        }

        await SetModEnabledAsync(mod, toggle.IsOn);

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

    private Task SetModEnabledAsync(ProfileMod mod, bool enabled) =>
        _owner!.RunAsync(async () =>
        {
            try
            {
                await ViewModel.SetEnabledAsync(mod.Id, enabled);
            }
            catch (InvalidOperationException exception)
            {
                _owner.ViewError = exception.Message;
            }
        }, "Molly could not save the mod’s enabled state.");

    private async Task MoveModAsync(ProfileMod mod, int direction)
    {
        if (!CanReorder)
        {
            return;
        }

        await _owner!.RunAsync(() => ViewModel.MoveAsync(mod.Id, direction), "Molly could not save the new load order.");

        var moved = _visibleMods.FirstOrDefault(row => row.Mod.Id == mod.Id);
        if (moved is not null)
        {
            ProfileList.ScrollIntoView(moved);
        }
    }

    private async void RemoveMod(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProfileModRow row })
        {
            await RemoveModsAsync([row.Mod]);
        }
    }

    private void OnModSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_owner is not null && !_refreshingList) RefreshModSelection(!_owner.CanShowDialog);
    }

    private void SelectAllMods(object sender, RoutedEventArgs e) => ProfileList.SelectAll();

    private void ClearModSelection(object sender, RoutedEventArgs e) => ProfileList.SelectedItems.Clear();

    private async void RemoveSelectedMods(object sender, RoutedEventArgs e)
    {
        var mods = ProfileList.SelectedItems.Cast<ProfileModRow>().Select(row => row.Mod).ToArray();
        if (mods.Length > 0) await RemoveModsAsync(mods);
    }

    private static ContentDialog CreateRemovalDialog(XamlRoot root, string profileName, ProfileMod[] mods)
    {
        string target = mods.Length == 1 ? $"“{mods[0].Name}”" : $"{mods.Length} selected mods";
        return new ContentDialog
        {
            XamlRoot = root,
            Title = mods.Length == 1 ? "Remove mod?" : "Remove selected mods?",
            Content = new TextBlock
            {
                Text = $"Remove {target} from “{profileName}”? Apply the profile to update the game.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Remove",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
    }

    private Task RemoveModsAsync(ProfileMod[] mods) =>
        _owner!.RunAsync(async () =>
        {
            var dialog = CreateRemovalDialog(XamlRoot, ViewModel.ActiveProfileName, mods);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            try
            {
                await ViewModel.RemoveAsync(mods.Select(mod => mod.Id).ToArray());
            }
            catch (InvalidOperationException exception)
            {
                _owner.ViewError = exception.Message;
            }
        }, "Molly could not remove the selected mods from the profile.");

    private void RefreshModSelection(bool busy)
    {
        int count = ProfileList.SelectedItems.Count;
        ModSelectionBar.Visibility = ShowWhen(count > 0);
        ModSelectionCount.Text = $"{count} selected";
        SelectAllModsButton.Content = _visibleMods.Length < ViewModel.ProfileMods.Count ? "Select visible" : "Select all";
        SelectAllModsButton.IsEnabled = !busy && count < _visibleMods.Length;
        ClearSelectionButton.IsEnabled = !busy && count > 0;
        RemoveSelectedButton.IsEnabled = !busy && count > 0;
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

    private enum ProfileAction { Create, Rename, Duplicate }

    private async void CreateProfile(object sender, RoutedEventArgs e) => await EditProfileAsync(ProfileAction.Create);

    private async void RenameProfile(object sender, RoutedEventArgs e) => await EditProfileAsync(ProfileAction.Rename);

    private async void DuplicateProfile(object sender, RoutedEventArgs e) => await EditProfileAsync(ProfileAction.Duplicate);

    private async void CompareProfiles(object sender, RoutedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } owner) return;
        bool create = false;
        await owner.RunAsync(async () =>
        {
            if (ViewModel.SavedProfiles.Count < 2)
            {
                var prompt = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "Compare profiles",
                    Content = "Create or import a second profile to see which mods are missing or different.",
                    PrimaryButtonText = "New profile",
                    CloseButtonText = "Close"
                };
                create = await prompt.ShowAsync() == ContentDialogResult.Primary;
                return;
            }

            var dialog = new ProfileComparisonDialog(ViewModel.SavedProfiles, ViewModel.ActiveProfileId, XamlRoot);
            await dialog.ShowAsync();
        }, "Molly could not compare these profiles.");
        if (create) await EditProfileAsync(ProfileAction.Create);
    }

    private Task EditProfileAsync(ProfileAction action) =>
        _owner!.RunAsync(async () =>
        {
            var (title, button, initialName) = action switch
            {
                ProfileAction.Rename => ("Rename profile", "Rename", ViewModel.ActiveProfileName),
                ProfileAction.Duplicate => ("Duplicate profile", "Duplicate", ViewModel.UniqueProfileName(ViewModel.ActiveProfileName)),
                _ => ("New profile", "Create profile", string.Empty),
            };
            var nameInput = new TextBox
            {
                Header = "Profile name",
                PlaceholderText = "Enter a name",
                MaxLength = 64,
                Text = initialName,
            };
            var copyMods = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = $"Start with the mods from {ViewModel.ActiveProfileName}",
                    TextWrapping = TextWrapping.Wrap,
                },
                Visibility = ShowWhen(action == ProfileAction.Create && ViewModel.ProfileMods.Count > 0),
            };
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(nameInput);
            content.Children.Add(copyMods);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = content,
                PrimaryButtonText = button,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                IsPrimaryButtonEnabled = action == ProfileAction.Duplicate,
            };
            nameInput.TextChanged += (_, _) =>
            {
                string requestedName = nameInput.Text.Trim();
                bool nameInUse = ViewModel.Profiles.Any(profile =>
                    (action != ProfileAction.Rename || profile.Id != ViewModel.ActiveProfileId) &&
                    string.Equals(profile.Name, requestedName, StringComparison.OrdinalIgnoreCase));
                nameInput.Description = nameInUse ? "A profile with that name already exists." : null;
                dialog.IsPrimaryButtonEnabled = requestedName.Length > 0 && !requestedName.Any(char.IsControl) &&
                    !nameInUse && (action != ProfileAction.Rename || requestedName != ViewModel.ActiveProfileName);
            };
            dialog.Opened += (_, _) =>
            {
                nameInput.Focus(FocusState.Programmatic);
                nameInput.SelectAll();
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                if (action == ProfileAction.Rename) await ViewModel.RenameProfileAsync(nameInput.Text);
                else await ViewModel.CreateProfileAsync(nameInput.Text, action == ProfileAction.Duplicate || copyMods.IsChecked == true);
            }
        }, "Molly could not save the profile. Check that the profile folder is writable.");

    private async void DeleteProfile(object sender, RoutedEventArgs e)
    {
        await _owner!.RunAsync(async () =>
        {
            var profileId = ViewModel.ActiveProfileId;
            string message = $"Delete “{ViewModel.ActiveProfileName}”? This can’t be undone.";
            if (ViewModel.ProfileMods.Count > 0)
            {
                message += "\n\nMolly will delete cached mods used only by this profile. Shared mods and original files will stay.";
            }
            if (ViewModel.Profiles.Count == 1) message += "\n\nMolly will create an empty default profile.";
            if (ViewModel.IsApplied) message += "\n\nMods currently applied to DRG will stay active until you apply another profile or disable them.";

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Delete profile?",
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Delete profile",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) await ViewModel.DeleteProfileAsync(profileId);
        }, "Molly could not delete the profile. Check that the profile folder is writable.");
    }

    private async Task TransferModAsync(ProfileMod mod, bool move)
    {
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
        await ChangeDeploymentAsync(ViewModel.ApplyAsync, "Molly could not apply the profile. Check that DRG is closed and the Steam folder is writable.");

    private async void DisableProfile(object sender, RoutedEventArgs e) =>
        await ChangeDeploymentAsync(ViewModel.DisableAsync, "Molly could not restore the Steam installation. Check that DRG is closed and try again.");

    private Task ChangeDeploymentAsync(Func<Task> action, string error) =>
        _owner!.RunAsync(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
            {
                _owner.ViewError = exception.Message;
            }
        }, error);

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
        bool gameActionPending = ViewModel.IsGameActionPending;
        bool running = ViewModel.IsGameRunning;
        bool canChangeInstallation = !busy && ViewModel.HasInstallation && !running && !gameActionPending;

        RefreshGameControls(gameActionPending, running);
        ProfileCount.Text = $"{enabledCount} of {mods.Count} mods enabled in profile";
        ProfileEmptyState.Visibility = ShowWhen(mods.Count == 0);
        ProfileNoMatchesState.Visibility = ShowWhen(mods.Count > 0 && _visibleMods.Length == 0);

        ApplyButton.IsEnabled = canChangeInstallation && (enabledCount > 0 || ViewModel.IsApplied);
        DisableButton.Visibility = ShowWhen(ViewModel.IsApplied);
        DisableButton.IsEnabled = canChangeInstallation && ViewModel.IsApplied;
        LaunchButton.IsEnabled = !busy && ViewModel.HasInstallation && !gameActionPending;
        RefreshProfileControls(busy, hasCredentials, mods);
    }

    private void RefreshGameControls(bool gameActionPending, bool running)
    {
        AppliedState.Text = ViewModel.IsApplied switch
        {
            false => "No profile applied",
            true when string.IsNullOrEmpty(ViewModel.AppliedProfileName) => "Molly mods applied",
            _ => $"Applied to DRG: {ViewModel.AppliedProfileName}",
        };
        ToolTipService.SetToolTip(AppliedState, AppliedState.Text);
        GamePatchIndicator.Visibility = ShowWhen(ViewModel.IsGamePatched);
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

    private void RefreshProfileControls(bool busy, bool hasCredentials, IReadOnlyList<ProfileMod> mods)
    {
        ActiveProfileSelector.IsEnabled = !busy && ViewModel.Profiles.Count > 0;
        NewProfileButton.IsEnabled = !busy;
        ManageProfileButton.IsEnabled = !busy;
        AddModsButton.IsEnabled = !busy;
        ModLinksInput.IsEnabled = !busy && hasCredentials;
        AddLinksButton.IsEnabled = ModLinksInput.IsEnabled && !string.IsNullOrWhiteSpace(ModLinksInput.Text);
        ModLinksInput.PlaceholderText = hasCredentials ? "Paste mod.io links, one per line" : "Set a mod.io API key in Settings";
        ReviewModUpdatesButton.IsEnabled = !busy && hasCredentials && mods.Any(mod => mod.ModIoId is not null);
        ProfileList.IsEnabled = !busy;
        RefreshModSelection(busy);
        if (!busy) SyncProfileSelector();
        if (!busy && hasCredentials) _ = ViewModel.LoadMissingProfileMetadataAsync();
    }

    internal void UpdateViewport(double width, double gutter, bool shortViewport)
    {
        WorkspaceHeader.Margin = new Thickness(gutter, shortViewport ? 8 : 18, gutter, shortViewport ? 8 : 16);
        SectionTitle.FontSize = shortViewport ? 24 : 30;
        ProfilePanel.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 6 : 12);
        GameBar.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 6 : 12);
        bool stackProfile = width < 720;
        ManageProfileLabel.Text = width < 430 ? "Manage" : "Manage profile";
        NewProfileLabel.Visibility = ShowWhen(width >= 480);
        Grid.SetRow(ProfileHeadline, stackProfile ? 1 : 0);
        Grid.SetColumn(ProfileHeadline, stackProfile ? 0 : 1);
        Grid.SetColumnSpan(ProfileHeadline, stackProfile ? 3 : 1);
        SetToolbarLayout(ProfileActions, width < 860);
        bool compact = width < 460;
        SetToolbarLayout(SelectionActions, width < 360);
        ModSelectionBar.Padding = compact ? new Thickness(6) : new Thickness(12, 8, 12, 8);
        ModSelectionCount.Margin = new Thickness(0, 0, 0, width < 360 ? 4 : 0);
        RemoveSelectedButton.Content = compact ? "Remove" : "Remove selected";
        DisableButton.Content = compact ? "Disable" : "Disable Molly mods";
        ApplyIcon.Visibility = GameActionIcon.Visibility = ShowWhen(!compact);
        ReviewModUpdatesLabel.Visibility = ShowWhen(width >= 730);
        Grid.SetColumnSpan(ProfileSearchInput, width < 360 ? 3 : 1);
        int toolRow = width < 360 ? 1 : 0;
        Grid.SetRow(ProfileSortSelector, toolRow);
        Grid.SetRow(ReviewModUpdatesButton, toolRow);
    }

    private static void SetToolbarLayout(FrameworkElement toolbar, bool stack)
    {
        Grid.SetRow(toolbar, stack ? 1 : 0);
        Grid.SetColumn(toolbar, stack ? 0 : 1);
        Grid.SetColumnSpan(toolbar, stack ? 2 : 1);
        toolbar.HorizontalAlignment = stack ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
    }

    private static Visibility ShowWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
}
