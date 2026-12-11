using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using Molly.Core.ModIo;
using Molly.Core.Steam;
using Molly.Core.Updates;
using Molly.Presentation;
using Windows.ApplicationModel.Core;

namespace Molly.Views;

public sealed partial class SettingsView : UserControl
{
    private const string RestartMessage = "Update ready. Reopen Molly to finish.";
    private readonly AppUpdateInstaller _installer = new();
    private MainPage? _owner;
    private CancellationTokenSource? _activeCheck;
    private AppUpdateRelease? _pendingUpdate;
    private bool _startupCheckStarted;
    private bool _updatePromptShown;
    private bool _restartPending;
    private string? _updateStatus;
    private (string Source, string Display) _installationPath = (string.Empty, string.Empty);

    public SettingsView()
    {
        InitializeComponent();
    }

    internal void Initialize(MainPage owner) => _owner = owner;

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
        SaveOAuthButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(OAuthInput.Password);
        SaveApiKeyButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(ApiKeyInput.Password);
        RemoveOAuthButton.IsEnabled = !busy && model.HasOAuthToken;
        RemoveApiKeyButton.IsEnabled = !busy && model.HasApiKey;

        AppUpdateVersion.Text = _installer.InstalledVersion is { } version
            ? $"Installed version {DisplayVersion(version)}"
            : "App updates are available in installed Molly release packages on Windows 10 version 2004 or later.";
        AppUpdateStatus.Text = _updateStatus ?? "";
        AppUpdateStatus.Visibility = _updateStatus is null ? Visibility.Collapsed : Visibility.Visible;
        CheckAppUpdateButton.IsEnabled = !busy && _installer.IsAvailable && _activeCheck is null && !_restartPending;
        CheckAppUpdateButton.Content = _pendingUpdate is null ? "Check for app updates" : "Review update";
    }

    internal void UpdateViewport(double gutter, bool shortViewport)
    {
        Title.Margin = new Thickness(gutter, shortViewport ? 13 : 25, gutter, shortViewport ? 11 : 22);
        Title.FontSize = shortViewport ? 27 : 33;
        ContentScroller.Margin = new Thickness(gutter, 0, gutter, shortViewport ? 8 : 14);
    }

    internal async Task CheckAppUpdateOnStartupAsync()
    {
        if (_startupCheckStarted || !_installer.IsAvailable)
        {
            return;
        }

        _startupCheckStarted = true;
        await CheckForUpdateAsync(automatically: true);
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
        if (!automatically)
        {
            _updateStatus = "Checking GitHub Releases…";
        }

        owner.RefreshControls();
        try
        {
            _pendingUpdate = await _installer.CheckAsync(check.Token);
            _updateStatus = (_pendingUpdate, automatically) switch
            {
                ({ } update, _) => $"Molly {DisplayVersion(update.Version)} is available.",
                (null, false) => "No newer Molly release found.",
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
        var description = new TextBlock
        {
            Text = $"Molly {DisplayVersion(release.Version)} is ready to download. Molly will restart when the update is ready.",
            TextWrapping = TextWrapping.Wrap,
        };
        var releaseNotes = new HyperlinkButton
        {
            Content = "View release notes",
            NavigateUri = release.ReleaseUri,
            Padding = new Thickness(0, 2, 0, 2),
        };
        var updateProgress = new ProgressBar { Visibility = Visibility.Collapsed };
        var updateStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(updateStatus, AutomationLiveSetting.Polite);
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(description);
        content.Children.Add(releaseNotes);
        content.Children.Add(updateProgress);
        content.Children.Add(updateStatus);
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
            releaseNotes.IsEnabled = false;
            updateProgress.IsIndeterminate = true;
            updateProgress.Visibility = Visibility.Visible;
            updateStatus.Visibility = Visibility.Visible;
            updateStatus.Text = "Preparing to download…";

            var progress = new Progress<AppUpdateProgress>(state =>
            {
                if (!staging)
                {
                    return;
                }

                updateStatus.Text = state.Percent is { } percent ? $"{state.Stage} ({percent:0}%)" : state.Stage;
                updateProgress.IsIndeterminate = state.Percent is null;
                updateProgress.Value = state.Percent ?? 0;
            });

            try
            {
                await _installer.InstallAsync(release, progress);
                _pendingUpdate = null;
                _restartPending = true;
                _updateStatus = RestartAfterUpdate();
                updateStatus.Text = _updateStatus;
                dialog.PrimaryButtonText = "";
                dialog.CloseButtonText = "Done";
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
                _updateStatus = "Molly could not install the update. Try again later.";
                updateStatus.Text = _updateStatus;
                dialog.IsPrimaryButtonEnabled = true;
                dialog.CloseButtonText = "Later";
                releaseNotes.IsEnabled = true;
            }
            finally
            {
                staging = false;
                updateProgress.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private static string RestartAfterUpdate()
    {
        try
        {
            return AppInstance.Restart(string.Empty) == AppRestartFailureReason.RestartPending
                ? "Windows is restarting Molly."
                : RestartMessage;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine(exception);
            return RestartMessage;
        }
    }

    private static string DisplayVersion(Version version) => version.Revision == 0 ? version.ToString(3) : version.ToString();
}
