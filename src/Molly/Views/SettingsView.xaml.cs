using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Molly.Core;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using Molly.Core.Updates;
using Molly.Presentation;
using Windows.ApplicationModel.Core;

namespace Molly.Views;

public sealed partial class SettingsView : UserControl
{
    private AppUpdateInstaller _installer = null!;
    private MainPage? _owner;
    private CancellationTokenSource? _activeCheck;
    private AppUpdateRelease? _pendingUpdate;
    private bool _startupCheckStarted;
    private bool _updatePromptShown;
    private bool _restartPending;
    private bool _isUpToDate;
    private string? _updateStatus;
    private ArchiveCacheUsage? _cacheUsage;
    private bool _showingStorage;
    private int _storageRequest;
    private (string Source, string Display) _installationPath = (string.Empty, string.Empty);

    public SettingsView()
    {
        InitializeComponent();
    }

    internal void Initialize(MainPage owner, AppUpdateInstaller installer)
    {
        _owner = owner;
        _installer = installer;
        AppUpdateVersion.Text = $"Version {DisplayVersion(AppUpdateInstaller.AppVersion)}";
        if (AppUpdateInstaller.GitCommit is { } commit)
            AppUpdateVersion.Text += $"  ·  Git commit {commit}";
        if (!installer.IsAvailable) _updateStatus = "App updates are available in the portable Molly release.";
    }

    internal void SetRegistrationStatus(bool registered)
    {
        UninstallSection.Visibility = _installer.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
        RegistrationWarning.Visibility = registered ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void Uninstall(object sender, RoutedEventArgs e)
    {
        if (_owner is null || _restartPending) return;
        await _owner.RunAsync(PromptForUninstallAsync, "Could not uninstall Molly. Close DRG and try again.");
    }

    internal async Task PromptForUninstallAsync()
    {
        if (_owner is not { } owner || AppUpdateInstaller.Executable is not { } executable) return;
        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            Title = "Uninstall Molly?",
            Content = "Close DRG first. Molly will restore the game executable and lobby name, remove its mod PAK, UE4SS files and in-game runtime, then remove this launcher.\n\n" +
                executable + "\n\nYour profiles, downloads, saved credentials and game saves will stay on this PC.",
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        bool removing = false;
        dialog.Closing += (_, e) => e.Cancel = removing;
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            removing = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.CloseButtonText = "";
            dialog.Content = "Restoring Deep Rock Galactic…";
            try
            {
                await PortableUninstaller.RemoveAsync(owner.ViewModel.UninstallAsync);
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                dialog.Title = "Molly is still installed";
                dialog.Content = ex is InvalidOperationException or InvalidDataException ? ex.Message :
                    "Close DRG and any other Molly windows. Check access to the game and launcher folders and try again.";
                dialog.IsPrimaryButtonEnabled = true;
                dialog.PrimaryButtonText = "Try again";
                dialog.CloseButtonText = "Cancel";
            }
            finally
            {
                removing = false;
                deferral.Complete();
            }
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !PortableUninstaller.Requested)
            Application.Current.Exit();
    }

    internal void RefreshControls(bool busy)
    {
        if (_owner is not { ViewModel: var model })
        {
            return;
        }

        if (model.HasInstallation && model.InstallationPath != _installationPath.Source)
        {
            var path = model.InstallationPath;
            _installationPath = (path, SteamInstallation.FormatPathForDisplay(path));
        }

        SettingsInstallationPath.Text = model.HasInstallation
            ? _installationPath.Display
            : "Select FSD-WindowsNoEditor.pak from the game’s Content\\Paks folder.";
        OAuthState.Text = model.HasOAuthToken ? "Token saved" : "No token saved";
        ApiKeyState.Text = model.HasApiKey ? "API key saved" : "No API key saved";
        ChoosePakButton.IsEnabled = !busy;
        DisableBuiltInModdingSwitch.IsEnabled = !busy && model.HasInstallation && !model.IsGameRunning && !model.IsGameActionPending;
        if (!busy) DisableBuiltInModdingSwitch.IsOn = model.DisableBuiltInModding;
        LobbyModListSwitch.IsEnabled = !busy && !model.IsGameRunning;
        LookupLobbyModsSwitch.IsEnabled = !busy && !model.IsGameRunning;
        if (!busy) LobbyModListSwitch.IsOn = model.ShowLobbyModList;
        if (!busy) LookupLobbyModsSwitch.IsOn = model.LookupLobbyMods;
        SaveOAuthButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(OAuthInput.Password);
        SaveApiKeyButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(ApiKeyInput.Password);
        RemoveOAuthButton.IsEnabled = !busy && model.HasOAuthToken;
        RemoveApiKeyButton.IsEnabled = !busy && model.HasApiKey;
        bool showStorage = !busy && Visibility == Visibility.Visible;
        if (showStorage != _showingStorage)
        {
            _showingStorage = showStorage;
            if (showStorage) _ = RefreshStorageAsync(model);
        }
        ClearUnusedCacheButton.IsEnabled = showStorage && _cacheUsage is { UnusedFiles: > 0 };

        AppUpdateStatus.Text = _updateStatus ?? "";
        AppUpdateStatusRow.Visibility = _updateStatus is null ? Visibility.Collapsed : Visibility.Visible;
        AppUpdateStatusIcon.Visibility = _isUpToDate ? Visibility.Visible : Visibility.Collapsed;
        CheckAppUpdateButton.IsEnabled = !busy && _installer.IsAvailable && _activeCheck is null && !_restartPending;
        WhatsNewButton.IsEnabled = !busy && !_restartPending;
        WhatsNewSchedule.IsEnabled = !busy && !_restartPending;
        if (!busy) WhatsNewSchedule.SelectedIndex = (int)model.ShowWhatsNew;
        UninstallButton.IsEnabled = !busy && !model.IsGameActionPending && !_restartPending;
        CheckAppUpdateButton.Content = (_activeCheck, _pendingUpdate, _isUpToDate) switch
        {
            (not null, _, _) => "Checking…",
            (_, not null, _) => "Review update",
            (_, _, true) => "Check again",
            _ => "Check for updates",
        };
    }

    private async Task RefreshStorageAsync(MainPageViewModel model)
    {
        int request = ++_storageRequest;
        _cacheUsage = null;
        try
        {
            var usage = await model.GetCacheUsageAsync();
            if (request != _storageRequest) return;
            _cacheUsage = usage;
            CacheUsageText.Text = $"{MainPage.FormatFileSize(usage.TotalBytes)} cached  ·  {MainPage.FormatFileSize(usage.UnusedBytes)} unused";
            CacheHint.Text = usage.HasUnresolvedDependencies
                ? "Some dependencies are unresolved. Molly is keeping downloaded mods until it can verify which files are safe to remove."
                : "Molly removes unused versions when you update or remove mods. It keeps shared dependencies and disabled mods in every profile.";
            ClearUnusedCacheButton.IsEnabled = _showingStorage && usage.UnusedFiles > 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (request != _storageRequest) return;
            CacheUsageText.Text = "Molly couldn’t read the mod cache.";
            CacheHint.Text = "Check access to the Archives folder, then reopen Settings.";
        }
    }

    private async void ClearUnusedCache(object sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner || _cacheUsage is not { UnusedFiles: > 0 } usage) return;
        await owner.RunAsync(async () =>
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Clear unused files?",
                Content = new TextBlock
                {
                    Text = $"Free up to {MainPage.FormatFileSize(usage.UnusedBytes)} by removing unused downloads and cached copies of local mods. " +
                        "Molly will keep files needed by any profile, including disabled mods and dependencies. Your original imports stay where they are.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Clear unused files",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary) await owner.ViewModel.ClearUnusedCacheAsync();
        }, "Molly could not clear unused files. Check access to the Archives folder.");
    }

    internal void UpdateViewport(double gutter, bool shortViewport) =>
        MainPage.ApplySectionLayout(Title, ContentScroller, gutter, shortViewport);

    internal async Task CheckAppUpdateOnStartupAsync()
    {
        if (_startupCheckStarted || _owner is not { CanShowDialog: true, XamlRoot: { } root } owner)
        {
            return;
        }

        _startupCheckStarted = true;
        if (PortableUpdateWorker.Recovered)
        {
            _updateStatus = "Molly kept your previous version after an update failed.";
            owner.RefreshControls();
            return;
        }

        if (owner.ViewModel.ShowNotesOnStartup) await ShowWhatsNewAsync(owner, root);

        if (owner.IsLoaded) await CheckForUpdateAsync(automatically: true);
    }

    private async void ShowWhatsNew(object sender, RoutedEventArgs e)
    {
        if (_owner is { CanShowDialog: true, XamlRoot: { } root } owner && !_restartPending)
            await ShowWhatsNewAsync(owner, root);
    }

    private Task ShowWhatsNewAsync(MainPage owner, XamlRoot root) =>
        owner.RunAsync(() => new WhatsNewDialog(root).ShowNotesAsync(_installer.GetWhatsNewAsync),
            "Molly could not show what’s new. Try again in Settings.");

    private async void OnWhatsNewScheduleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } owner || _restartPending) return;
        var frequency = (WhatsNewFrequency)WhatsNewSchedule.SelectedIndex;
        if (!Enum.IsDefined(frequency) || frequency == owner.ViewModel.ShowWhatsNew) return;
        await owner.RunAsync(() => owner.ViewModel.SetWhatsNewFrequencyAsync(frequency),
            "Molly could not save your preference. Check access to settings.json.");
    }

    internal Task ShowPendingAppUpdateAsync() => ShowUpdateDialogAsync(automatically: true);

    private void OnUnloaded(object sender, RoutedEventArgs e) => _activeCheck?.Cancel();

    private async void ChooseGamePak(object sender, RoutedEventArgs e)
    {
        if (_owner is not { } owner)
        {
            return;
        }

        await owner.RunAsync(async () =>
        {
            var picker = MainPage.CreatePicker("Select Deep Rock Galactic’s base PAK", ".pak");
            if (await picker.PickSingleFileAsync() is { } result)
            {
                await owner.ViewModel.SelectInstallationAsync(result.Path);
            }
        }, "Molly could not open the game PAK. Select FSD-WindowsNoEditor.pak in the Steam installation.");
    }

    private async void OnDisableBuiltInModdingToggled(object sender, RoutedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } owner) return;
        bool disable = DisableBuiltInModdingSwitch.IsOn;
        if (disable == owner.ViewModel.DisableBuiltInModding) return;

        await owner.RunAsync(async () =>
        {
            if (disable)
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = "Patch Deep Rock Galactic?",
                    Content = "Molly backs up the game executable and disables the built-in mod manager for Steam launches while a profile is applied. After a game update, open Molly with DRG closed to check compatibility and reapply the patch. Disabling mods or uninstalling the portable release restores the original.",
                    PrimaryButtonText = "Enable patch",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }

            try
            {
                await owner.ViewModel.SetDisableBuiltInModdingAsync(disable);
            }
            catch (InvalidOperationException exception)
            {
                owner.ViewError = exception.Message;
            }
        }, "Molly could not change the game patch. Close DRG and check access to the Steam folder and settings.json.");
    }

    private async void OnLobbyModListToggled(object sender, RoutedEventArgs e)
    {
        if (_owner is not { CanShowDialog: true } owner) return;
        var model = owner.ViewModel;
        bool publish = ReferenceEquals(sender, LobbyModListSwitch) ? LobbyModListSwitch.IsOn : model.ShowLobbyModList;
        bool lookup = ReferenceEquals(sender, LookupLobbyModsSwitch) ? LookupLobbyModsSwitch.IsOn : model.LookupLobbyMods;
        if (publish == model.ShowLobbyModList && lookup == model.LookupLobbyMods) return;
        await owner.RunAsync(() => model.SetLobbyOptionsAsync(publish, lookup),
            "Molly could not update lobby settings. Close DRG and check access to settings.json.");
    }

    private void OnCredentialChanged(object sender, RoutedEventArgs e) => _owner?.RefreshControls();

    private async void SaveOAuth(object sender, RoutedEventArgs e) =>
        await SaveCredentialAsync(ModIoCredentialKind.OAuthToken, OAuthInput);

    private async void SaveApiKey(object sender, RoutedEventArgs e) =>
        await SaveCredentialAsync(ModIoCredentialKind.ApiKey, ApiKeyInput);

    private async Task SaveCredentialAsync(ModIoCredentialKind kind, PasswordBox input)
    {
        if (_owner is not { } owner)
        {
            return;
        }

        string value = input.Password.Trim();
        input.Password = string.Empty;
        if (value.Length > 0)
        {
            await owner.RunAsync(() => owner.ViewModel.SaveCredentialAsync(kind, value), "Molly could not save this credential.");
        }
    }

    private async void RemoveOAuth(object sender, RoutedEventArgs e)
    {
        if (_owner is { } owner)
        {
            await owner.RunAsync(() => owner.ViewModel.RemoveCredentialAsync(ModIoCredentialKind.OAuthToken), "Molly could not remove the OAuth token.");
        }
    }

    private async void RemoveApiKey(object sender, RoutedEventArgs e)
    {
        if (_owner is { } owner)
        {
            await owner.RunAsync(() => owner.ViewModel.RemoveCredentialAsync(ModIoCredentialKind.ApiKey), "Molly could not remove the API key.");
        }
    }

    private async void CheckAppUpdate(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null)
        {
            await CheckForUpdateAsync(automatically: false);
        }
        else
        {
            await ShowUpdateDialogAsync(automatically: false);
        }
    }

    private async Task CheckForUpdateAsync(bool automatically)
    {
        if (_owner is not { } owner || _activeCheck is not null || _restartPending || !_installer.IsAvailable)
        {
            return;
        }

        using var check = new CancellationTokenSource();
        _activeCheck = check;
        _isUpToDate = false;
        _updateStatus = null;

        owner.RefreshControls();
        try
        {
            var result = await _installer.CheckAsync(check.Token);
            _pendingUpdate = result?.Update;
            _isUpToDate = result is { Update: null };
            _updateStatus = (_pendingUpdate, _isUpToDate, automatically) switch
            {
                ({ } update, _, _) => $"Molly {DisplayVersion(update.Version)} is available.",
                (_, true, _) => "You're up to date.",
                (_, _, false) => "No update is available for this install.",
                _ => null,
            };
        }
        catch (OperationCanceledException) when (check.IsCancellationRequested)
        {
            _updateStatus = null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _updateStatus = automatically ? null : "Could not check GitHub Releases. Try again later.";
        }
        finally
        {
            _activeCheck = null;
            owner.RefreshControls();
        }

        await ShowUpdateDialogAsync(automatically);
    }

    private Task ShowUpdateDialogAsync(bool automatically)
    {
        if (_owner is not { CanShowDialog: true, XamlRoot: { } xamlRoot } owner || _pendingUpdate is not { } update ||
            _activeCheck is not null || _restartPending || (automatically && _updatePromptShown))
        {
            return Task.CompletedTask;
        }

        _updatePromptShown = true;
        return owner.RunAsync(() => PromptForUpdateAsync(xamlRoot, update), "Molly could not open the app update.");
    }

    private async Task PromptForUpdateAsync(XamlRoot xamlRoot, AppUpdateRelease release)
    {
        var content = new AppUpdateDialogContent(release, DisplayVersion(release.Version), xamlRoot.Size.Height);
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "Update available",
            Content = content,
            PrimaryButtonText = "Update now",
            CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Close,
        };

        bool staging = false;
        dialog.Closing += (_, e) => e.Cancel = staging;
        dialog.PrimaryButtonClick += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            e.Cancel = true;
            staging = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.CloseButtonText = "";
            content.BeginDownload();

            var progress = new Progress<AppUpdateProgress>(state =>
            {
                if (!staging)
                {
                    return;
                }

                content.ReportProgress(state);
            });

            try
            {
                await _installer.InstallAsync(release, progress);
                _pendingUpdate = null;
                _restartPending = true;
                _updateStatus = "Restarting Molly…";
                dialog.PrimaryButtonText = "";
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
                _updateStatus = "Molly could not install the update. Try again later.";
                dialog.IsPrimaryButtonEnabled = true;
                dialog.CloseButtonText = "Later";
            }
            finally
            {
                staging = false;
                content.EndDownload(_updateStatus ?? "");
                deferral.Complete();
            }

            if (_restartPending) Application.Current.Exit();
        };

        await dialog.ShowAsync();
    }

    private static string DisplayVersion(Version version) => version.Revision == 0 ? version.ToString(3) : version.ToString();
}
