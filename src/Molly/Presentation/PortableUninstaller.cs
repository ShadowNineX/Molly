using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Win32;
using Molly.Core.Steam;

namespace Molly.Presentation;

// Only the self-contained release owns an Installed apps entry. The development MSIX is managed by Windows.
internal static class PortableUninstaller
{
    private const string RegistryPath = DrgLaunchRepair.RegistryPath;
    private const string Argument = "--uninstall";
    private static string Command(string executable) => $"\"{executable}\" {Argument}";

    internal static bool Requested => AppUpdateInstaller.Executable is not null &&
        Environment.GetCommandLineArgs() is [_, Argument];

    internal static bool Register(out Version? previousVersion)
    {
        previousVersion = null;
        if (AppUpdateInstaller.Executable is not { } executable) return true;
        try
        {
            using var entry = Registry.CurrentUser.CreateSubKey(RegistryPath);
            // Releases before the in-app notes already recorded their version here.
            Version.TryParse(entry.GetValue("DisplayVersion") as string, out previousVersion);
            entry.SetValue("DisplayName", "Molly");
            entry.SetValue("DisplayIcon", $"\"{executable}\",0");
            entry.SetValue("DisplayVersion", typeof(PortableUninstaller).Assembly.GetName().Version!.ToString(3));
            entry.SetValue("Publisher", "ShadowNineX");
            entry.SetValue("NoModify", 1, RegistryValueKind.DWord);
            entry.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            entry.SetValue("UninstallString", Command(executable));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Debug.WriteLine(ex);
            return false;
        }
    }

    internal static async Task RemoveAsync(Func<Task> restoreGame)
    {
        var executable = AppUpdateInstaller.Executable ?? throw new InvalidOperationException("Run the portable release to uninstall Molly.");
        using var entry = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
        if (entry?.GetValue("UninstallString") is string registered &&
            !string.Equals(registered, Command(executable), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A different copy of Molly is registered. Open that copy to uninstall it.");

        if ((File.GetAttributes(executable) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Open the original Molly executable to uninstall it.");

        using var app = Process.GetCurrentProcess();
        var others = Process.GetProcessesByName(app.ProcessName);
        try
        {
            if (others.Any(other => other.Id != app.Id && !other.HasExited &&
                string.Equals(other.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Close the other Molly window, then try again.");
        }
        finally
        {
            foreach (var other in others) other.Dispose();
        }

        await using var file = File.OpenRead(executable);
        string digest = Convert.ToHexString(await SHA256.HashDataAsync(file));
        await restoreGame();

        // Windows locks a running image. Start a one-shot helper only after cleanup has succeeded.
        // Paths are data, never script text. The helper pins this process before allowing it to exit.
        var shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        string[] arguments = ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", FinishRemoval];
        var start = new ProcessStartInfo(shell, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        start.Environment["MOLLY_PARENT"] = app.Id.ToString(CultureInfo.InvariantCulture);
        start.Environment["MOLLY_DIGEST"] = digest;
        start.Environment["MOLLY_ENTRY"] = RegistryPath;
        start.Environment["MOLLY_COMMAND"] = Command(executable);
        using var helper = Process.Start(start) ?? throw new IOException("Could not start the uninstall helper.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        if (await helper.StandardOutput.ReadLineAsync(timeout.Token) != "ready")
            throw new InvalidOperationException("Molly restored DRG but could not prepare to remove the launcher. Check folder permissions and try again.");
        await helper.StandardInput.WriteLineAsync("remove");
    }

    private const string FinishRemoval = """
        $ErrorActionPreference = 'Stop'
        $app = [Diagnostics.Process]::GetProcessById([int]$env:MOLLY_PARENT)
        $null = $app.Handle
        $exe = $app.MainModule.FileName
        if (('"' + $exe + '" --uninstall') -ine $env:MOLLY_COMMAND) { exit 1 }
        [Console]::WriteLine('ready')
        if ([Console]::ReadLine() -ne 'remove' -or !$app.WaitForExit(60000)) { exit 1 }
        if (([IO.File]::GetAttributes($exe) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { exit 1 }
        $sha = [Security.Cryptography.SHA256]::Create()
        $file = [IO.File]::Open($exe, 'Open', 'Read', 'Delete')
        try {
            $digest = [BitConverter]::ToString($sha.ComputeHash($file)).Replace('-', '')
            if ($digest -ne $env:MOLLY_DIGEST) { exit 1 }
            [IO.File]::Delete($exe)
        } finally {
            $file.Dispose()
            $sha.Dispose()
        }
        $root = [Microsoft.Win32.Registry]::CurrentUser
        $entry = $root.OpenSubKey($env:MOLLY_ENTRY)
        if ($entry -and $entry.GetValue('UninstallString') -ieq $env:MOLLY_COMMAND) {
            $entry.Dispose()
            $root.DeleteSubKey($env:MOLLY_ENTRY, $false)
        }
        """;
}
