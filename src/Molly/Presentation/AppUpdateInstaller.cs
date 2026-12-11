using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using Molly.Core.Updates;
using Windows.ApplicationModel;
using Windows.Management.Deployment;
using Windows.System;

namespace Molly.Presentation;

internal sealed partial class AppUpdateInstaller
{
    private const string CleanupArgument = "--clean-completed-molly-update";
    private const uint RestartOnlyOnUpdate = 1 | 2 | 8;
    private static readonly TimeSpan MinimumRestartUptime = TimeSpan.FromSeconds(61);
    private static readonly long StartupTimestamp = Stopwatch.GetTimestamp();
    private static readonly HttpClient HttpClient = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly GitHubAppUpdates _releases = new(HttpClient);
    private readonly InstalledPackage? _package = ReadInstalledPackage();
    private readonly SemaphoreSlim _installation = new(1, 1);
    private bool _restartPending;

    public bool IsAvailable => _package is not null;

    public Version? InstalledVersion => _package?.Version;

    public Task<AppUpdateRelease?> CheckAsync(CancellationToken cancellationToken = default)
    {
        return _package is { } package && !_restartPending
            ? CheckReleaseAsync(package, cancellationToken)
            : Task.FromResult<AppUpdateRelease?>(null);
    }

    public async Task InstallAsync(
        AppUpdateRelease release,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var package = _package ?? throw new InvalidOperationException("Updates require an installed Molly MSIX package.");
        await _installation.WaitAsync(cancellationToken);
        try
        {
            if (_restartPending || release.Version <= package.Version)
            {
                throw new InvalidOperationException("This Molly update is already installed or ready after restart.");
            }

            await StageAsync(package, release, progress, cancellationToken);
            _restartPending = true;
        }
        finally
        {
            _installation.Release();
        }
    }

    private async Task<AppUpdateRelease?> CheckReleaseAsync(InstalledPackage package, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await _releases.GetLatestAsync(package.Version, package.Architecture, timeout.Token);
    }

    private async Task StageAsync(
        InstalledPackage package,
        AppUpdateRelease release,
        IProgress<AppUpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            throw new PlatformNotSupportedException("Molly updates require Windows 10 version 2004 or later.");
        }

        var stagingId = Guid.NewGuid();
        string directory = GetStagingDirectory(stagingId);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "Molly.msix");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
            {
                await _releases.DownloadAsync(release, package.Architecture, file, progress, timeout.Token);
            }

            progress?.Report(new AppUpdateProgress("Verifying update package", null));
            ValidateIdentity(path, package, release.Version);
            cancellationToken.ThrowIfCancellationRequested();

            // Restart Manager only relaunches processes that have been running for at least 60 seconds.
            var remaining = MinimumRestartUptime - Stopwatch.GetElapsedTime(StartupTimestamp);
            if (remaining > TimeSpan.Zero)
            {
                progress?.Report(new AppUpdateProgress("Waiting for Windows to allow the restart", null));
                await Task.Delay(remaining, cancellationToken);
            }

            progress?.Report(new AppUpdateProgress("Installing update and restarting Molly", null));
            Marshal.ThrowExceptionForHR(RegisterApplicationRestart($"{CleanupArgument} {stagingId:N}", RestartOnlyOnUpdate));
            try
            {
                var manager = new PackageManager();
                var result = await manager.AddPackageByUriAsync(new Uri(path), new AddPackageOptions
                {
                    ForceTargetAppShutdown = true,
                });
                if (result.ExtendedErrorCode is { } error && error.HResult != 0)
                {
                    throw new InvalidOperationException("Windows could not install the Molly update.", error);
                }
            }
            finally
            {
                _ = UnregisterApplicationRestart();
            }
        }
        finally
        {
            DeleteStagedPackage(directory);
        }
    }

    internal static void CleanUpCompletedUpdate()
    {
        if (Environment.GetCommandLineArgs() is [_, CleanupArgument, var value] &&
            Guid.TryParseExact(value, "N", out var stagingId))
        {
            DeleteStagedPackage(GetStagingDirectory(stagingId));
        }
    }

    private static string GetStagingDirectory(Guid stagingId) =>
        Path.Combine(Path.GetTempPath(), $"Molly-update-{stagingId:N}");

    private static void DeleteStagedPackage(string directory)
    {
        try
        {
            File.Delete(Path.Combine(directory, "Molly.msix"));
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(exception);
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, uint flags);

    [LibraryImport("kernel32.dll")]
    private static partial int UnregisterApplicationRestart();

    private static void ValidateIdentity(string path, InstalledPackage current, Version version)
    {
        const int maxManifestSize = 1024 * 1024;
        XNamespace manifestNamespace = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        using var archive = ZipFile.OpenRead(path);
        var entries = archive.Entries.Where(entry => entry.FullName == "AppxManifest.xml").Take(2).ToArray();
        if (entries is not [ZipArchiveEntry { Length: > 0 and <= maxManifestSize } manifest])
        {
            throw new InvalidDataException("This update is missing a valid Windows package manifest.");
        }

        using var stream = manifest.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = maxManifestSize,
        });
        var root = XDocument.Load(reader).Root;
        var identity = root?.Name == manifestNamespace + "Package" ? root.Element(manifestNamespace + "Identity") : null;
        if (identity is null ||
            (string?)identity.Attribute("Name") != current.Name ||
            (string?)identity.Attribute("Publisher") != current.Publisher ||
            (string?)identity.Attribute("Version") != version.ToString(4) ||
            !string.Equals((string?)identity.Attribute("ProcessorArchitecture"), current.Architecture, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The update package identity does not match this Molly installation.");
        }
    }

    private static InstalledPackage? ReadInstalledPackage()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            return null;
        }

        Package package;
        try
        {
            package = Package.Current;
        }
        catch (COMException exception) when (exception.HResult == unchecked((int)0x80073D54))
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        if (package.IsDevelopmentMode || package.SignatureKind == PackageSignatureKind.None)
        {
            return null;
        }

        var id = package.Id;
        string? architecture = id.Architecture switch
        {
            ProcessorArchitecture.X64 => "x64",
            ProcessorArchitecture.X86 => "x86",
            ProcessorArchitecture.Arm64 => "arm64",
            _ => null,
        };
        var version = id.Version;
        return architecture is null ? null : new InstalledPackage(
            id.Name, id.Publisher, architecture, new Version(version.Major, version.Minor, version.Build, version.Revision));
    }

    private sealed record InstalledPackage(string Name, string Publisher, string Architecture, Version Version);
}
