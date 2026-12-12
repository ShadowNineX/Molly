using Microsoft.UI.Xaml;
using Molly.Core;
using Molly.Core.ModIo;
using Molly.Core.Profiles;
using Molly.Core.Steam;
using Molly.Core.Updates;
using Molly.Presentation;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Molly;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    internal static Window? MainWindow { get; private set; }

    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        if (await PortableUpdateWorker.TryHandleLaunchAsync()) return;

        MainWindow = CreateMainWindow();
        MainWindow.Activate();
        PortableUpdateWorker.ReportReady();
    }

    private static MainWindow CreateMainWindow()
    {
        var directory = MainPageViewModel.DataDirectory;
        var credentials = new CredentialStore(Path.Combine(directory, "Credentials"));
        var modIo = new ModIoClientFactory(credentials.ReadAsync);
        var github = new HttpClient(ApiTransport.CreateHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        var model = new MainPageViewModel(credentials, modIo, new ProfileStore(directory), new ModDeployment(directory),
            new DrgRuntimeDeployment(directory), new Ue4ssDeployment(directory, github));

        var installer = new AppUpdateInstaller(new GitHubAppUpdates(github));
        var window = new MainWindow(new MainPage(model, installer));
        window.Closed += (_, _) =>
        {
            modIo.Dispose();
            github.Dispose();
        };
        return window;
    }
}
