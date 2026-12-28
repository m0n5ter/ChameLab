using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.Win32;

namespace ChameLab.Desktop;

/// <summary>Per-user Windows installer and uninstaller implemented directly in C# without Inno Setup.</summary>
internal static class WindowsInstaller
{
    private const string NoticeResourcePrefix = "ChameLab.Notice.";
    private const string ExecutableName = "ChameLab.exe";
    private const string StartMenuFolderName = "ChameLab";
    private const string AppShortcutName = "ChameLab.lnk";
    private const string UninstallShortcutName = "Uninstall ChameLab.lnk";
    private const uint ClsctxInprocServer = 1;
    private const uint CoinitApartmentThreaded = 0x2;
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private static readonly string[] KnownNoticeFiles = ["csj2k.txt", "lua.md"];
    private static readonly string[] LegacyInstallFiles = [".chamelab-installation", "unins000.exe", "unins000.dat"];

    internal sealed record SilentInstallOptions(string InstallDirectory, bool DesktopShortcut, string? LogPath);

    internal static bool TryParseSilentInstallArgs(string[] args, string defaultDirectory, out SilentInstallOptions? options)
    {
        options = null;
        var silent = false;
        var directory = defaultDirectory;
        var desktopShortcut = true;
        string? logPath = null;

        foreach (var raw in args)
        {
            if (raw.Equals("/VERYSILENT", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("/SILENT", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("--install-silent", StringComparison.OrdinalIgnoreCase))
            {
                silent = true;
            }
            else if (raw.StartsWith("/DIR=", StringComparison.OrdinalIgnoreCase))
            {
                var value = Unquote(raw[5..]);
                if (!string.IsNullOrWhiteSpace(value)) directory = value;
            }
            else if (raw.StartsWith("/TASKS=", StringComparison.OrdinalIgnoreCase))
            {
                var value = Unquote(raw[7..]);
                desktopShortcut = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(task => task.Equals("desktopicon", StringComparison.OrdinalIgnoreCase));
            }
            else if (raw.StartsWith("/LOG=", StringComparison.OrdinalIgnoreCase))
            {
                var value = Unquote(raw[5..]);
                if (!string.IsNullOrWhiteSpace(value)) logPath = value;
            }
        }

        if (!silent) return false;
        options = new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)), desktopShortcut, logPath);
        return true;
    }

    [SupportedOSPlatform("windows")]
    internal static void Install(
        string sourceExecutable,
        string installDirectory,
        bool desktopShortcut,
        string version,
        string? startMenuRoot = null,
        string? desktopDirectory = null,
        string? registryKeyPath = null)
    {
        if (!File.Exists(sourceExecutable))
            throw new FileNotFoundException("Source executable not found.", sourceExecutable);

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
        Directory.CreateDirectory(directory);

        var targetExecutable = Path.Combine(directory, ExecutableName);
        if (!InstalledApplication.SamePath(sourceExecutable, targetExecutable))
            CopyWithReplace(sourceExecutable, targetExecutable);

        var totalBytes = new FileInfo(targetExecutable).Length;
        totalBytes += ExtractNotices(directory);

        // Remove legacy markers and Inno Setup uninstaller files from prior installations.
        foreach (var legacy in LegacyInstallFiles)
            TryDeleteFile(Path.Combine(directory, legacy));

        var startMenuDirectory = Path.Combine(
            startMenuRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            StartMenuFolderName);
        Directory.CreateDirectory(startMenuDirectory);
        RemoveAppShortcuts(startMenuDirectory);
        CreateShortcut(
            Path.Combine(startMenuDirectory, AppShortcutName),
            targetExecutable,
            arguments: "",
            workingDirectory: directory,
            description: "ChameLab",
            iconPath: targetExecutable);
        CreateShortcut(
            Path.Combine(startMenuDirectory, UninstallShortcutName),
            targetExecutable,
            arguments: "--uninstall",
            workingDirectory: directory,
            description: "Uninstall ChameLab",
            iconPath: targetExecutable);

        if (desktopShortcut)
        {
            var desktopDir = desktopDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            Directory.CreateDirectory(desktopDir);
            CreateShortcut(
                Path.Combine(desktopDir, AppShortcutName),
                targetExecutable,
                arguments: "",
                workingDirectory: directory,
                description: "ChameLab",
                iconPath: targetExecutable);
        }

        WriteUninstallRegistry(
            registryKeyPath ?? InstalledApplication.WindowsKey,
            directory,
            targetExecutable,
            version,
            totalBytes);
    }

    [SupportedOSPlatform("windows")]
    internal static void Uninstall(
        string executablePath,
        string? startMenuRoot = null,
        string? desktopDirectory = null,
        string? registryKeyPath = null)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetDirectoryName(executablePath)!));

        if (File.Exists(executablePath))
            DeleteFileWithRetry(executablePath);

        var noticesDirectory = Path.Combine(directory, "notices");
        if (Directory.Exists(noticesDirectory))
        {
            foreach (var name in KnownNoticeFiles.Concat(EmbeddedNoticeNames()).Distinct(StringComparer.OrdinalIgnoreCase))
                TryDeleteFile(Path.Combine(noticesDirectory, name));
            DeleteDirectoryIfEmpty(noticesDirectory);
        }

        foreach (var legacy in LegacyInstallFiles)
            TryDeleteFile(Path.Combine(directory, legacy));

        DeleteDirectoryIfEmpty(directory);

        var startMenuDirectory = Path.Combine(
            startMenuRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            StartMenuFolderName);
        if (Directory.Exists(startMenuDirectory))
        {
            RemoveAppShortcuts(startMenuDirectory);
            DeleteDirectoryIfEmpty(startMenuDirectory);
        }

        var desktopShortcut = Path.Combine(
            desktopDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            AppShortcutName);
        TryDeleteFile(desktopShortcut);

        Registry.CurrentUser.DeleteSubKeyTree(registryKeyPath ?? InstalledApplication.WindowsKey, throwOnMissingSubKey: false);
    }

    internal static void WriteLog(string? logPath, string message)
    {
        if (string.IsNullOrWhiteSpace(logPath)) return;
        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(logPath));
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.AppendAllText(logPath, $"[{DateTime.UtcNow:O}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Logging failures must not prevent installation.
        }
    }

    [SupportedOSPlatform("windows")]
    internal static unsafe void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string arguments,
        string workingDirectory,
        string description,
        string iconPath,
        int iconIndex = 0)
    {
        var hrInit = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
        if (hrInit < 0 && hrInit != RpcEChangedMode) Marshal.ThrowExceptionForHR(hrInit);
        var uninitialize = hrInit >= 0;
        var shellLink = IntPtr.Zero;
        var persistFile = IntPtr.Zero;
        try
        {
            var clsid = new Guid("00021401-0000-0000-C000-000000000046"); // CLSID_ShellLink
            var iidShellLink = new Guid("000214F9-0000-0000-C000-000000000046"); // IID_IShellLinkW
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iidShellLink, out shellLink);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            var vtable = *(IntPtr**)shellLink;
            var setDescription = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtable[7];
            var setWorkingDirectory = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtable[9];
            var setArguments = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtable[11];
            var setIconLocation = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)vtable[17];
            var setPath = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtable[20];

            fixed (char* pTarget = targetPath)
                ThrowIfFailed(setPath(shellLink, pTarget));
            fixed (char* pArgs = arguments)
                ThrowIfFailed(setArguments(shellLink, pArgs));
            fixed (char* pWorkDir = workingDirectory)
                ThrowIfFailed(setWorkingDirectory(shellLink, pWorkDir));
            fixed (char* pDesc = description)
                ThrowIfFailed(setDescription(shellLink, pDesc));
            fixed (char* pIcon = iconPath)
                ThrowIfFailed(setIconLocation(shellLink, pIcon, iconIndex));

            var queryInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[0];
            var iidPersistFile = new Guid("0000010B-0000-0000-C000-000000000046"); // IID_IPersistFile
            ThrowIfFailed(queryInterface(shellLink, &iidPersistFile, &persistFile));

            var persistVtable = *(IntPtr**)persistFile;
            var save = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)persistVtable[6];
            fixed (char* pShortcut = shortcutPath)
                ThrowIfFailed(save(persistFile, pShortcut, 1));
        }
        finally
        {
            ReleaseCom(persistFile);
            ReleaseCom(shellLink);
            if (uninitialize) CoUninitialize();
        }
    }

    [SupportedOSPlatform("windows")]
    internal static unsafe (string Target, string Arguments) ReadShortcut(string shortcutPath)
    {
        var hrInit = CoInitializeEx(IntPtr.Zero, CoinitApartmentThreaded);
        if (hrInit < 0 && hrInit != RpcEChangedMode) Marshal.ThrowExceptionForHR(hrInit);
        var uninitialize = hrInit >= 0;
        var shellLink = IntPtr.Zero;
        var persistFile = IntPtr.Zero;
        try
        {
            var clsid = new Guid("00021401-0000-0000-C000-000000000046");
            var iidShellLink = new Guid("000214F9-0000-0000-C000-000000000046");
            ThrowIfFailed(CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iidShellLink, out shellLink));

            var vtable = *(IntPtr**)shellLink;
            var queryInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[0];
            var iidPersistFile = new Guid("0000010B-0000-0000-C000-000000000046");
            ThrowIfFailed(queryInterface(shellLink, &iidPersistFile, &persistFile));

            var persistVtable = *(IntPtr**)persistFile;
            var load = (delegate* unmanaged[Stdcall]<IntPtr, char*, uint, int>)persistVtable[5];
            fixed (char* pShortcut = shortcutPath)
                ThrowIfFailed(load(persistFile, pShortcut, 0)); // STGM_READ

            var getPath = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, IntPtr, uint, int>)vtable[3];
            var getArguments = (delegate* unmanaged[Stdcall]<IntPtr, char*, int, int>)vtable[10];

            var pathBuffer = new char[1024];
            var argsBuffer = new char[1024];
            fixed (char* pPath = pathBuffer)
                ThrowIfFailed(getPath(shellLink, pPath, pathBuffer.Length, IntPtr.Zero, 0));
            fixed (char* pArgs = argsBuffer)
                ThrowIfFailed(getArguments(shellLink, pArgs, argsBuffer.Length));

            return (TrimNull(pathBuffer), TrimNull(argsBuffer));
        }
        finally
        {
            ReleaseCom(persistFile);
            ReleaseCom(shellLink);
            if (uninitialize) CoUninitialize();
        }
    }

    [SupportedOSPlatform("windows")]
    private static void WriteUninstallRegistry(
        string keyPath,
        string installDirectory,
        string targetExecutable,
        string version,
        long totalBytes)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new IOException("Could not create Windows uninstall registry key.");
        key.SetValue("DisplayName", "ChameLab", RegistryValueKind.String);
        key.SetValue("DisplayVersion", version, RegistryValueKind.String);
        key.SetValue("Publisher", "m0n5ter", RegistryValueKind.String);
        key.SetValue("URLInfoAbout", "https://chamelab.net/", RegistryValueKind.String);
        key.SetValue("InstallLocation", installDirectory, RegistryValueKind.String);
        key.SetValue("DisplayIcon", targetExecutable, RegistryValueKind.String);
        key.SetValue("UninstallString", $"\"{targetExecutable}\" --uninstall", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", $"\"{targetExecutable}\" --uninstall --silent", RegistryValueKind.String);
        key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture), RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Clamp((totalBytes + 1023) / 1024, 1, int.MaxValue), RegistryValueKind.DWord);
        key.DeleteValue("ChameLabNativeUninstaller", throwOnMissingValue: false);
    }

    private static long ExtractNotices(string installDirectory)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resources = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(NoticeResourcePrefix, StringComparison.Ordinal))
            .ToArray();
        if (resources.Length == 0) return 0;

        var noticesDirectory = Path.Combine(installDirectory, "notices");
        Directory.CreateDirectory(noticesDirectory);
        long totalBytes = 0;
        foreach (var resource in resources)
        {
            var fileName = resource[NoticeResourcePrefix.Length..];
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains('/') || fileName.Contains('\\')) continue;
            using var input = assembly.GetManifestResourceStream(resource);
            if (input is null) continue;
            var target = Path.Combine(noticesDirectory, fileName);
            var temp = Path.Combine(noticesDirectory, $".{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    input.CopyTo(output);
                MoveWithRetry(temp, target);
                totalBytes += new FileInfo(target).Length;
            }
            finally
            {
                TryDeleteFile(temp);
            }
        }
        return totalBytes;
    }

    private static IEnumerable<string> EmbeddedNoticeNames() =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .Where(name => name.StartsWith(NoticeResourcePrefix, StringComparison.Ordinal))
            .Select(name => name[NoticeResourcePrefix.Length..]);

    private static void CopyWithReplace(string source, string destination)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var temp = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(source, temp, overwrite: false);
            MoveWithRetry(temp, destination);
        }
        finally
        {
            TryDeleteFile(temp);
        }
    }

    private static void MoveWithRetry(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 20 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(250);
            }
        }
    }

    private static void DeleteFileWithRetry(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (attempt < 20 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(250);
            }
        }
    }

    private static void RemoveAppShortcuts(string startMenuDirectory)
    {
        foreach (var file in Directory.GetFiles(startMenuDirectory, "*.lnk"))
        {
            if (Path.GetFileName(file).Contains("ChameLab", StringComparison.OrdinalIgnoreCase))
                TryDeleteFile(file);
        }
    }

    private static void DeleteDirectoryIfEmpty(string directory)
    {
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Unquote(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"' ? trimmed[1..^1] : trimmed;
    }

    private static string TrimNull(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return end < 0 ? new string(buffer) : new string(buffer, 0, end);
    }

    private static void ThrowIfFailed(int hr)
    {
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
    }

    private static unsafe void ReleaseCom(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return;
        var vtable = *(IntPtr**)pointer;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        release(pointer);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);
}
