using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace ChameLab.Desktop;

/// <summary>Native OS registration identifies installed apps; setup flags belong in installation.json.</summary>
internal sealed record InstalledApplication(string Executable, string Format, string Version, string? Uninstaller = null)
{
    internal const string WindowsKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{5BF0772A-C8A2-4B65-ABE8-D796F173585B}_is1";
    internal const string BundleId = "io.github.m0n5ter.chamelab";
    private static InstalledApplication? _cached;
    private static bool _loaded;

    internal static InstalledApplication? Find()
    {
        if (_loaded) return _cached;
        _loaded = true;
        return _cached = Read();
    }

    internal static void Refresh() { _loaded = false; _cached = null; }

    internal static bool SamePath(string left, string right) => NormalizePath(left).Equals(NormalizePath(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static string NormalizePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) return Path.TrimEndingDirectorySeparator(full);
        // macOS exposes /tmp and /var through /private. Native process paths can use the
        // resolved spelling while the parent passed the symlink spelling to the helper.
        var root = Path.GetPathRoot(full)!;
        var resolved = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            resolved = Path.Combine(resolved, part);
            FileSystemInfo info = Directory.Exists(resolved) ? new DirectoryInfo(resolved) : new FileInfo(resolved);
            if (info.Exists && info.ResolveLinkTarget(returnFinalTarget: true) is { } target) resolved = target.FullName;
        }
        return Path.TrimEndingDirectorySeparator(resolved);
    }

    private static InstalledApplication? Read()
    {
        if (OperatingSystem.IsWindows())
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(WindowsKey);
            if (key?.GetValue("InstallLocation") is not string directory) return null;
            var executable = Path.Combine(directory, "ChameLab.exe");
            if (!File.Exists(executable)) return null;
            var uninstaller = key.GetValue("ChameLabNativeUninstaller") as string;
            // Installs made before the custom uninstaller registered the native command directly.
            if (uninstaller is null && key.GetValue("UninstallString") is string command)
                uninstaller = command.Trim().Trim('"');
            return new(executable, "windows", key.GetValue("DisplayVersion") as string ?? "", uninstaller);
        }
        if (OperatingSystem.IsMacOS())
        {
            const string contents = "/Applications/ChameLab.app/Contents";
            var executable = Path.Combine(contents, "MacOS/ChameLab");
            var plist = Path.Combine(contents, "Info.plist");
            if (!File.Exists(executable) || !File.Exists(plist)) return null;
            var dictionary = XDocument.Load(plist).Root?.Element("dict");
            string? Value(string name) => dictionary?.Elements("key").FirstOrDefault(k => k.Value == name)?.ElementsAfterSelf().FirstOrDefault()?.Value;
            return Value("CFBundleIdentifier") == BundleId ? new(executable, "pkg", Value("ChameLabVersion") ?? "") : null;
        }
        const string linuxExecutable = "/opt/chamelab/ChameLab";
        if (!File.Exists(linuxExecutable)) return null;
        if (Query("/usr/bin/dpkg-query", ["--show", "--showformat=${Version}", "chamelab"]) is { } deb)
            return new(linuxExecutable, "deb", deb.Replace("+dev.", "-dev."));
        if (Query("/usr/bin/rpm", ["-q", "--queryformat", "%{VERSION}", "chamelab"]) is { } rpm)
            return new(linuxExecutable, "rpm", rpm.Replace("+dev.", "-dev."));
        return null;
    }

    private static string? Query(string executable, string[] args)
    {
        if (!File.Exists(executable)) return null;
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info);
        if (process is null) return null;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000)) { process.Kill(); return null; }
        _ = error.GetAwaiter().GetResult();
        return process.ExitCode == 0 && output.GetAwaiter().GetResult().Trim() is { Length: > 0 } value ? value : null;
    }
}
