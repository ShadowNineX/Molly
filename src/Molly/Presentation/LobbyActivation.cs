using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Molly.Core.Steam;
using Windows.ApplicationModel.Activation;

namespace Molly.Presentation;

internal static class LobbyActivation
{
    internal static void RegisterPortable(bool enabled)
    {
        if (AppUpdateInstaller.Executable is { } exe)
        {
            if (enabled)
                ActivationRegistrationManager.RegisterForProtocolActivation(SteamModListReporter.Scheme, exe, "Molly DRG lobby", exe);
            else
                ActivationRegistrationManager.UnregisterForProtocolActivation(SteamModListReporter.Scheme, exe);
        }
    }

    internal static async Task<bool> TryHandleAsync()
    {
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        if (activation.Kind != ExtendedActivationKind.Protocol) return false;
        if (App.MainWindow is not null) return true;
        try
        {
            if (activation.Data is IProtocolActivatedEventArgs protocol)
                await SteamModListReporter.RunForActivationAsync(protocol.Uri.OriginalString, MainPageViewModel.DataDirectory);
        }
        catch (Exception exception)
        {
            // Game exit during activation, missing files and Steam failures must never open the manager.
            Debug.WriteLine($"Lobby reporting stopped ({exception.GetType().Name}).");
        }
        finally { Application.Current.Exit(); }
        return true;
    }
}
