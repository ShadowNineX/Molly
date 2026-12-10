using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using Molly.Core.Updates;
using Windows.ApplicationModel;
using Windows.Management.Deployment;
using Windows.System;

namespace Molly.Presentation;

internal sealed class AppUpdateInstaller
{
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

        string directory = Directory.CreateTempSubdirectory("Molly-update-").FullName;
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

            // Windows validates package signing and takes ownership of staged files.
            // If Molly is still in use, registration waits for the next activation.
            progress?.Report(new AppUpdateProgress("Staging update for restart", null));
            var manager = new PackageManager();
            var result = await manager.AddPackageByUriAsync(new Uri(path), new AddPackageOptions
            {
                DeferRegistrationWhenPackagesAreInUse = true,
            });
            if (result.ExtendedErrorCode is { } error && error.HResult != 0)
            {
                throw new InvalidOperationException("Windows could not stage the Molly update.", error);
            }
        }
        finally
        {
            try
            {
                File.Delete(path);
                Directory.Delete(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }
    }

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
