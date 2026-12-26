using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Molly.Core.Updates;

namespace Molly.Presentation;

internal sealed class AppUpdateInstaller(GitHubAppUpdates releases)
{
    private static readonly Assembly AppAssembly = typeof(AppUpdateInstaller).Assembly;
    internal static readonly Version AppVersion = AppAssembly.GetName().Version!;
    private static readonly string? BuildVersion = AppAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    internal static readonly string? GitCommit = GitHubAppUpdates.GitCommit(BuildVersion);
    internal static readonly string? Executable = FindPortableExecutable();

    private readonly SemaphoreSlim _installation = new(1, 1);
    private bool _restartPending;

    public bool IsAvailable => Executable is not null;
    public Version? InstalledVersion => IsAvailable ? AppVersion : null;

    private static string ArchitectureName => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.X86 => "x86",
        Architecture.Arm64 => "arm64",
        _ => throw new PlatformNotSupportedException("Molly cannot update this process architecture."),
    };

    internal Task<WhatsNew?> GetWhatsNewAsync(CancellationToken cancellationToken) =>
        releases.GetWhatsNewAsync(AppVersion, BuildVersion, cancellationToken);

    public async Task<AppUpdateCheck?> CheckAsync(CancellationToken cancellationToken = default)
    {
        if (InstalledVersion is not { } version || _restartPending) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await releases.CheckLatestAsync(version, ArchitectureName, timeout.Token);
    }

    public async Task InstallAsync(
        AppUpdateRelease release,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (Executable is not { } executable || InstalledVersion is not { } version)
        {
            throw new InvalidOperationException("Updates require a portable Molly release.");
        }

        await _installation.WaitAsync(cancellationToken);
        try
        {
            if (_restartPending || release.Version <= version)
            {
                throw new InvalidOperationException("This Molly update is already installed or ready after restart.");
            }

            await DownloadAndStartWorkerAsync(executable, release, progress, cancellationToken);
            _restartPending = true;
        }
        finally
        {
            _installation.Release();
        }
    }

    private async Task DownloadAndStartWorkerAsync(
        string executable,
        AppUpdateRelease release,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        string directory = PortableUpdateWorker.CreateStagingDirectory(executable);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));

            string path = Path.Combine(directory, PortableUpdateWorker.PackageFileName);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                await releases.DownloadAsync(release, ArchitectureName, file, progress, timeout.Token);
            }

            if (!MatchesMollyVersion(path, release.Version))
            {
                throw new InvalidDataException("This executable does not match the advertised Molly release version.");
            }

            progress?.Report(new AppUpdateProgress("Preparing to restart Molly", null));
            await PortableUpdateWorker.StartAsync(directory, release.Sha256, timeout.Token);
        }
        catch
        {
            PortableUpdateWorker.DiscardStagingDirectory(directory);
            throw;
        }
    }

    private static string? FindPortableExecutable()
    {
        if (Environment.ProcessPath is not { } path || AppVersion is not { } version ||
            !AppAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Any(attribute => attribute is { Key: "MollyDistribution", Value: "Portable" }))
        {
            return null;
        }

        try
        {
            return MatchesMollyVersion(path, version) ? path : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool MatchesMollyVersion(string path, Version version)
    {
        var metadata = FileVersionInfo.GetVersionInfo(path);
        return metadata.ProductName == "Molly" && Version.TryParse(metadata.FileVersion, out var actual) && actual == version;
    }
}
