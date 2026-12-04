using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Services;

namespace ChameLab.Desktop;

/// <summary>The custom wizard runs from a private temporary copy so it can remove the app and its data.</summary>
internal static class DesktopUninstall
{
    private const string HelperPrefix = "ChameLab-uninstall-";
    private static InstalledApplication? _application;
    private static string? _directory;
    internal static bool Silent { get; private set; }
    internal static bool RemoveData { get; private set; }
    internal static string? NativeCacheDirectory => _directory is null ? null : Path.Combine(_directory, "native");

    internal static void Open() => Start([]);

    internal static void Start(string[] args)
    {
        var application = InstalledApplication.Find() ?? throw new IOException(Strings.Setup_NotInstalled);
        var directory = Path.Combine(Path.GetTempPath(), HelperPrefix + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var executable = Path.Combine(directory, OperatingSystem.IsWindows() ? "ChameLab-uninstall.exe" : "ChameLab-uninstall");
        File.Copy(Environment.ProcessPath!, executable);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var plan = Path.Combine(directory, "uninstall.json");
        File.WriteAllText(plan, new JsonObject
        {
            ["target"] = application.Executable, ["format"] = application.Format, ["version"] = application.Version,
            ["uninstaller"] = application.Uninstaller, ["silent"] = args.Contains("--silent"), ["removeData"] = args.Contains("--remove-data"),
        }.ToJsonString());
        var start = Info(executable, ["--chamelab-uninstall", plan]);
        start.RedirectStandardOutput = false;
        start.RedirectStandardError = false;
        using var process = Process.Start(start) ?? throw new IOException(Strings.Setup_StartFailed);
        // This launcher must exit: Windows cannot remove its executable while it is mapped.
    }

    internal static void Initialize(string plan)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(plan))!;
        if (!IsHelperDirectory(directory) || !InstalledApplication.SamePath(directory, AppContext.BaseDirectory))
            throw new IOException(Strings.Setup_InvalidPackage);
        using var document = JsonDocument.Parse(File.ReadAllText(plan));
        var root = document.RootElement;
        var installed = InstalledApplication.Find() ?? throw new IOException(Strings.Setup_NotInstalled);
        if (!InstalledApplication.SamePath(installed.Executable, root.GetProperty("target").GetString()!))
            throw new IOException(Strings.Setup_InvalidPackage);
        _application = installed;
        _directory = directory;
        Silent = root.GetProperty("silent").GetBoolean();
        RemoveData = root.GetProperty("removeData").GetBoolean();
    }

    internal static async Task ExecuteAsync(bool removeData, CancellationToken ct)
    {
        var application = _application ?? throw new IOException(Strings.Setup_NotInstalled);
        await SingleInstance.RequestExitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (File.Exists(application.Executable))
        {
            ProcessStartInfo start;
            if (OperatingSystem.IsWindows())
            {
                var uninstaller = application.Uninstaller ?? throw new IOException(Strings.Setup_NotInstalled);
                if (!File.Exists(uninstaller) || !InstalledApplication.SamePath(Path.GetDirectoryName(uninstaller)!, Path.GetDirectoryName(application.Executable)!))
                    throw new IOException(Strings.Setup_InvalidPackage);
                start = Info(uninstaller, ["/CHAMELAB_NATIVE=1", "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=" + Path.Combine(_directory!, "native-uninstall.log")]);
            }
            else if (OperatingSystem.IsMacOS())
            {
                const string command = "/usr/sbin/pkgutil --forget io.github.m0n5ter.chamelab >/dev/null 2>&1; /bin/rm -rf -- /Applications/ChameLab.app";
                start = Environment.IsPrivilegedProcess ? Info("/bin/sh", ["-c", command])
                    : Info("/usr/bin/osascript", ["-e", "do shell script \"" + command + "\" with administrator privileges"]);
            }
            else
            {
                var command = application.Format == "deb" ? "/usr/bin/apt-get remove --yes chamelab" : "/usr/bin/dnf remove --assumeyes chamelab";
                var script = command + " && /bin/rm -rf -- /opt/chamelab";
                start = Environment.IsPrivilegedProcess ? Info("/bin/sh", ["-c", script])
                    : Info("/usr/bin/pkexec", ["/bin/sh", "-c", script]);
            }
            using var process = Process.Start(start) ?? throw new IOException(Strings.Setup_StartFailed);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            // As with installation, never kill a native package transaction partway through.
            await process.WaitForExitAsync();
            _ = await output;
            var detail = await error;
            if (process.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(detail) ? process.ExitCode.ToString() : detail.Trim());
        }
        if (OperatingSystem.IsWindows()) DeleteApplicationDirectory(application.Executable);
        if (File.Exists(application.Executable)) throw new IOException(Strings.Setup_CloseApp);
        RemoveAutostart(application.Executable);
        var data = new FileKeyValueStore().RootDirectory;
        // The helper's libraries are in its temporary directory, outside these user directories.
        DeleteDirectory(NativeLibraryBundle.UserCacheDirectory);
        var cacheParent = Path.GetDirectoryName(NativeLibraryBundle.UserCacheDirectory)!;
        if (!InstalledApplication.SamePath(cacheParent, data) && Directory.Exists(cacheParent) && !Directory.EnumerateFileSystemEntries(cacheParent).Any())
            Directory.Delete(cacheParent);
        DeleteDirectory(Path.Combine(data, "installer-cache"));
        if (removeData) DeleteDirectory(data);
        else DesktopSetup.State.Update(state => state with
        {
            InstalledExecutable = null, InstalledVersion = null, PackageFormat = null, InstalledReadyVersion = null,
        });
        InstalledApplication.Refresh();
    }

    private static void DeleteApplicationDirectory(string executable)
    {
        var directory = Path.GetFullPath(Path.GetDirectoryName(executable)!);
        // Remove generated leftovers only inside our own named app directory. A legacy custom
        // location can contain unrelated files; the native backend removes its recorded files.
        if (Path.GetFileName(directory).Equals("ChameLab", StringComparison.OrdinalIgnoreCase)) DeleteDirectory(directory);
        else if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static void RemoveAutostart(string executable)
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key?.GetValue("ChameLab") is string value && value == $"\"{executable}\" --background") key.DeleteValue("ChameLab");
            return;
        }
        // These are ChameLab's own named entries; shared OS settings are left intact.
        Autostart.IsEnabled = false;
    }

    internal static void CleanHelper()
    {
        if (_directory is not { } directory || !IsHelperDirectory(directory)) return;
        if (!OperatingSystem.IsWindows()) { DeleteDirectory(directory); return; }
        // Wait outside the helper, then remove its executable and loaded libraries after they close.
        var escaped = directory.Replace("'", "''");
        using var current = Process.GetCurrentProcess();
        var script = $"$helper = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; "
            + $"if ($helper -and $helper.StartTime.ToUniversalTime().Ticks -eq {current.StartTime.ToUniversalTime().Ticks}) {{ $helper.WaitForExit() }}; "
            + $"for ($attempt = 0; $attempt -lt 20; $attempt++) {{ try {{ Remove-Item -LiteralPath '{escaped}' -Recurse -Force -ErrorAction Stop; break }} catch {{ Start-Sleep -Milliseconds 250 }} }}";
        var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
    }

    private static bool IsHelperDirectory(string directory)
    {
        var resolved = InstalledApplication.NormalizePath(directory);
        return InstalledApplication.SamePath(Path.GetDirectoryName(resolved)!, Path.GetTempPath())
            && Path.GetFileName(resolved).StartsWith(HelperPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(Path.GetFileName(resolved)[HelperPrefix.Length..], "N", out _);
    }

    private static ProcessStartInfo Info(string executable, string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }
}
