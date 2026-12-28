using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChameLab.Localization;
using ChameLab.Services;

namespace ChameLab.Desktop;

internal sealed record SetupRequest(bool Apply = false, bool Complete = false, bool Preview = false,
    string? Package = null, string? Hash = null, int ParentId = 0, long ParentStarted = 0,
    string? Target = null, string? Ready = null, string? Version = null,
    AppInstallerAsset? Download = null, bool InstallingPreview = false, bool Portable = false, bool Uninstall = false);

internal static class DesktopSetup
{
    private const string ResourcesPrefix = "ChameLab.Setup.";
    internal static InstallationStateStore State { get; } = new(AppServices.Store);
    private static bool _updating;
    private static bool _inheritInstalledLanguage;
    private static string? _selectedDirectory;
    private static bool? _selectedDesktopShortcut;
    internal static SetupRequest Request { get; private set; } = new();
    internal static bool HasPackages => Assembly.GetExecutingAssembly().GetManifestResourceNames().Any(n => n.StartsWith(ResourcesPrefix, StringComparison.Ordinal));
    internal static bool CanSelfInstall => OperatingSystem.IsWindows()
        && Assembly.GetExecutingAssembly().GetManifestResourceInfo("ChameLab.NativeLibs.sha256") is not null;
    internal static bool HasInstaller => HasPackages || CanSelfInstall;
    internal static string ApplicationVersion => typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion?.Split('+')[0] ?? AppUpdateService.CurrentVersion;
    internal static string FirmwareVersion => Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "ChameLabFirmwareVersion")?.Value ?? "-";
    internal static bool PortableReadySeen => State.Read().PortableReadyVersion == ApplicationVersion;
    internal static bool CanConfigureInstallation => OperatingSystem.IsWindows() && !Request.Apply && !Request.Uninstall
        && (Request.Preview || !ExistingInstallation);

    internal static void SetInstallationOptions(string directory, bool desktopShortcut)
    {
        if (!CanConfigureInstallation) throw new InvalidOperationException("Installation options are fixed during updates.");
        directory = Environment.ExpandEnvironmentVariables(directory.Trim());
        try
        {
            if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException();
            directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var data = new FileKeyValueStore().RootDirectory;
            if (directory == Path.GetPathRoot(directory) || File.Exists(directory)
                || InstalledApplication.SamePath(directory, data)
                || directory.StartsWith(Path.TrimEndingDirectorySeparator(data) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException();
            if (!Request.Preview)
            {
                Directory.CreateDirectory(directory);
                using var probe = new FileStream(Path.Combine(directory, ".chamelab-write-" + Guid.NewGuid().ToString("N")),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { throw new ArgumentException(Strings.Setup_InvalidFolder, nameof(directory), ex); }
        _selectedDirectory = directory;
        _selectedDesktopShortcut = desktopShortcut;
    }

    internal static void InitializeLanguage()
    {
        _inheritInstalledLanguage = ExistingInstallation;
        if (_inheritInstalledLanguage) LocalizationService.ApplySaved();
        else LocalizationService.Apply("");
    }

    internal static void VerifyPackages(string directory)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resources = assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcesPrefix, StringComparison.Ordinal)).ToArray();
        if (resources.Length == 0) throw new InvalidDataException("No embedded installer packages.");
        foreach (var resource in resources)
        {
            using var input = assembly.GetManifestResourceStream(resource)!;
            using var expected = File.OpenRead(Path.Combine(directory, resource[ResourcesPrefix.Length..]));
            if (!SHA256.HashData(input).SequenceEqual(SHA256.HashData(expected))) throw new InvalidDataException(resource);
        }
    }

    internal static string? InstalledFormat => InstalledApplication.Find() is { } installed
        && InstalledApplication.SamePath(installed.Executable, Environment.ProcessPath!) ? installed.Format : null;

    internal static bool Configure(string[] args)
    {
        if (args is ["--chamelab-uninstall", var uninstallPlan])
        {
            DesktopUninstall.Initialize(uninstallPlan);
            Request = new(Uninstall: true, Version: InstalledApplication.Find()?.Version);
            return true;
        }
        if (args.Contains("--setup-preview-uninstall")) { Request = new(Preview: true, Uninstall: true); return true; }
        if (args is ["--chamelab-update-plan", var plan])
        {
            using var document = JsonDocument.Parse(File.ReadAllText(plan));
            var root = document.RootElement;
            Request = new(Apply: true, ParentId: root.GetProperty("pid").GetInt32(),
                ParentStarted: root.GetProperty("started").GetInt64(), Target: root.GetProperty("target").GetString(),
                Ready: root.GetProperty("ready").GetString(), Version: root.GetProperty("version").GetString(),
                Download: new AppInstallerAsset(root.GetProperty("name").GetString()!,
                    new Uri(root.GetProperty("url").GetString()!), root.GetProperty("size").GetInt64(), root.GetProperty("sha256").GetString()!));
            return true;
        }
        if (args is ["--chamelab-apply", var package, var hash, var pid, var started, var target, var ready, var version])
        {
            Request = new(Apply: true, Package: package, Hash: hash, ParentId: int.Parse(pid, CultureInfo.InvariantCulture),
                ParentStarted: long.Parse(started, CultureInfo.InvariantCulture), Target: target, Ready: ready, Version: version);
            return true;
        }
        if (args is ["--chamelab-update", var pid2, var started2, var target2, var ready2, var version2] && HasInstaller)
        {
            Request = new(Apply: true, ParentId: int.Parse(pid2, CultureInfo.InvariantCulture),
                ParentStarted: long.Parse(started2, CultureInfo.InvariantCulture), Target: target2, Ready: ready2, Version: version2);
            return true;
        }
        if (args.Contains("--setup-preview-complete")) { Request = new(Preview: true, Complete: true); return true; }
        if (args.Contains("--setup-preview-installing")) { Request = new(Preview: true, InstallingPreview: true); return true; }
        if (args.Contains("--setup-preview")) { Request = new(Preview: true); return true; }
        if (args.Contains("--setup")) return true;
        State.EnsureCreated();
        if (args.Contains("--run-portable") || args.Contains(Autostart.BackgroundArgument)) return false;
        var state = State.Read();
        if (InstalledFormat is not null)
        {
            // Native package-manager and Windows installations show the same completion page on first launch.
            RememberInstallation();
            if (state.InstalledReadyVersion != ApplicationVersion)
            { Request = new(Complete: true); return true; }
            return false;
        }
        if (HasInstaller)
        {
            if (!ExistingInstallation && state.PortableLaunchAccepted)
            {
                if (PortableReadySeen) return false;
                Request = new(Complete: true, Portable: true);
            }
            return true;
        }
#if DEBUG
        return false;
#else
        return AppUpdateService.IsSupported && !state.PortableLaunchAccepted;
#endif
    }

    internal static string TargetExecutable
    {
        get
        {
            if (Request.Target is { } target) return target;
            if (CanConfigureInstallation && _selectedDirectory is { } directory) return Path.Combine(directory, "ChameLab.exe");
            if (InstalledApplication.Find() is { } installed) return installed.Executable;
            if (OperatingSystem.IsWindows())
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ChameLab", "ChameLab.exe");
            }
            return OperatingSystem.IsMacOS() ? "/Applications/ChameLab.app/Contents/MacOS/ChameLab" : "/opt/chamelab/ChameLab";
        }
    }

    internal static bool ExistingInstallation => InstalledApplication.Find() is not null;

    internal static string? InstalledVersion() => InstalledApplication.Find()?.Version;

    internal static string NativeExtension => OperatingSystem.IsWindows() ? ".exe" : OperatingSystem.IsMacOS() ? ".pkg"
        : InstalledApplication.Find()?.Format == "rpm" || InstalledApplication.Find() is null && !File.Exists("/usr/bin/apt-get") ? ".rpm" : ".deb";

    internal static string Rid => OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsMacOS()
        ? RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64" : "linux-x64";

    internal static AppInstallerAsset SelectAsset(AppRelease release) =>
        AppInstallerDownload.Select(release, Rid, NativeExtension)
        ?? throw new InvalidOperationException(Strings.Setup_NoPackage);

    internal static string WorkDirectory()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChameLab", "installer-cache", Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static void CleanCache()
    {
        try { CleanCacheCore(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanCacheCore()
    {
        var root = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChameLab", "installer-cache"));
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.GetDirectories(root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
                || !Path.GetFullPath(directory).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || Directory.GetLastWriteTimeUtc(directory) > DateTime.UtcNow.AddDays(-7)) continue;
            try { Directory.Delete(directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal static async Task<string> ExtractPackageAsync(string directory, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "package" + NativeExtension);
        if (OperatingSystem.IsWindows() && !HasPackages)
        {
            // Older installed versions call --extract-setup-package on the downloaded universal EXE.
            File.Copy(Environment.ProcessPath!, path, overwrite: true);
            return path;
        }
        var assembly = Assembly.GetExecutingAssembly();
        var name = assembly.GetManifestResourceNames().SingleOrDefault(n => n.StartsWith(ResourcesPrefix, StringComparison.Ordinal)
            && n.EndsWith(NativeExtension, StringComparison.Ordinal)) ?? throw new InvalidOperationException(Strings.Setup_NoPackage);
        await using var input = assembly.GetManifestResourceStream(name)!;
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        await input.CopyToAsync(output, ct);
        return path;
    }

    internal static async Task ShowUpdateAsync(AppRelease release)
    {
        if (_updating) return;
        _updating = true;
        try
        {
            var asset = SelectAsset(release);
            var directory = WorkDirectory();
            var ready = Path.Combine(directory, "ready");
            var target = Environment.ProcessPath!;
            var helper = Path.Combine(directory, OperatingSystem.IsWindows() ? "ChameLab-update.exe" : "ChameLab-update");
            File.Copy(target, helper);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(helper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var parent = Process.GetCurrentProcess();
            var plan = Path.Combine(directory, "update.json");
            File.WriteAllText(plan, new JsonObject
            {
                ["pid"] = parent.Id, ["started"] = parent.StartTime.ToUniversalTime().Ticks,
                ["target"] = target, ["ready"] = ready, ["version"] = release.Tag.TrimStart('v'),
                ["name"] = asset.Name, ["url"] = asset.Url.AbsoluteUri, ["size"] = asset.Size, ["sha256"] = asset.Sha256,
            }.ToJsonString());
            using var process = Start(helper, ["--chamelab-update-plan", plan]);
            // The helper owns the one wizard window from download through completion.
            // Keep the app alive if the user cancels or the download fails.
            var startupDeadline = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(ready + ".started"))
            {
                if (process.HasExited) return;
                if (DateTime.UtcNow > startupDeadline) throw new IOException(Strings.Setup_StartFailed);
                await Task.Delay(100);
            }
            var deadline = DateTime.UtcNow.AddMinutes(20);
            while (!File.Exists(ready))
            {
                if (process.HasExited) return;
                if (DateTime.UtcNow > deadline) throw new IOException(Strings.Setup_StartFailed);
                await Task.Delay(200);
            }
            App.QuitDesktopForUpdate();
        }
        finally { _updating = false; }
    }

    internal static async Task WaitForParentAsync(CancellationToken ct)
    {
        if (Request.ParentId <= 0) return;
        Process parent;
        try { parent = Process.GetProcessById(Request.ParentId); }
        catch (ArgumentException) { return; }
        using (parent)
        {
            if (parent.StartTime.ToUniversalTime().Ticks != Request.ParentStarted) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try { await parent.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException(Strings.Setup_CloseApp); }
        }
    }

    internal static async Task InstallAsync(string package, CancellationToken ct)
    {
        if (Request.Hash is { } expected)
        {
            await using var input = File.OpenRead(package);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ct));
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(Strings.Setup_InvalidPackage);
        }
        var extension = Path.GetExtension(package);
        if (OperatingSystem.IsWindows() && extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var installDir = Path.GetDirectoryName(TargetExecutable)!;
            var desktopShortcut = _selectedDesktopShortcut ?? State.Read().DesktopShortcut;
            if (InstalledApplication.SamePath(package, Environment.ProcessPath!))
            {
                await Task.Run(() => { if (OperatingSystem.IsWindows()) WindowsInstaller.Install(package, installDir, desktopShortcut, ApplicationVersion); }, ct);
                InstalledApplication.Refresh();
                if (!File.Exists(TargetExecutable)) throw new IOException(Strings.Setup_StartFailed);
                return;
            }
        }
        ProcessStartInfo start;
        if (OperatingSystem.IsWindows() && extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            start = Info(package, ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/RESTARTEXITCODE=3010", "/CLOSEAPPLICATIONS",
                "/LOG=" + Path.Combine(Path.GetDirectoryName(package)!, "native-install.log"), "/DIR=" + Path.GetDirectoryName(TargetExecutable),
                "/TASKS=" + ((_selectedDesktopShortcut ?? State.Read().DesktopShortcut) ? "desktopicon" : "")]);
        }
        else if (OperatingSystem.IsMacOS() && extension == ".pkg")
        {
            var command = "/usr/sbin/installer -pkg " + ShellQuote(package) + " -target /";
            var script = "do shell script \"" + command.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\" with administrator privileges";
            start = Info("/usr/bin/osascript", ["-e", script]);
        }
        else if (OperatingSystem.IsLinux() && extension is ".deb" or ".rpm")
        {
            var manager = extension == ".deb" ? "/usr/bin/apt-get" : "/usr/bin/dnf";
            if (!File.Exists("/usr/bin/pkexec") || !File.Exists(manager)) throw new IOException(Strings.Setup_NoManager);
            start = Info("/usr/bin/pkexec", [manager, "install", "--assumeyes", package]);
            if (extension == ".deb") start.ArgumentList[2] = "--yes";
        }
        else throw new InvalidDataException(Strings.Setup_InvalidPackage);
        // Authentication can be cancelled in the OS dialog. Never cancel/kill a package manager
        // midway through a transaction: wait for its exit code before touching the UI or payload.
        using var process = Process.Start(start) ?? throw new IOException(Strings.Setup_StartFailed);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        _ = await output;
        var detail = await error;
        if (process.ExitCode == 3010) throw new IOException(Strings.Setup_RestartRequired);
        if (process.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(detail) ? $"{process.ExitCode}" : detail.Trim());
        InstalledApplication.Refresh();
        if (!File.Exists(TargetExecutable)) throw new IOException(Strings.Setup_StartFailed);
    }

    internal static void Complete()
    {
        if (Request.Preview) return;
        SaveInitialTheme();
        if (!_inheritInstalledLanguage) AppSettings.Set("language", "");
        RememberInstallation();
        State.Update(state => state with
        {
            InstalledReadyVersion = Request.Version ?? ApplicationVersion,
            DesktopShortcut = _selectedDesktopShortcut ?? state.DesktopShortcut,
        });
    }
    internal static void RememberPortableReady()
    {
        if (Request.Preview) return;
        SaveInitialTheme();
        State.Update(state => state with { PortableLaunchAccepted = true, PortableReadyVersion = ApplicationVersion });
    }
    internal static void RunPortable()
    {
        SaveInitialTheme();
        State.Update(state => state with { PortableLaunchAccepted = true });
        Start(Environment.ProcessPath!, ["--run-portable"]);
    }
    internal static void OpenInstalled() => Start(TargetExecutable, ["--run-portable"]);
    internal static void OpenWizard()
    {
        using var process = Start(Environment.ProcessPath!, ["--setup"]);
    }
    private static void RememberInstallation()
    {
        if (InstalledApplication.Find() is not { } installed) return;
        var state = State.Read();
        if (state.InstalledExecutable == installed.Executable && state.InstalledVersion == installed.Version && state.PackageFormat == installed.Format) return;
        State.Update(value => value with
        {
            InstalledExecutable = installed.Executable, InstalledVersion = installed.Version, PackageFormat = installed.Format,
        });
    }
    private static void SaveInitialTheme()
    {
        // The old app may have saved its window placement while the helper was starting.
        // Reload after it exits so recording the initial theme cannot overwrite those saves.
        AppSettings.Reload();
        if (AppSettings.GetString("theme") is null)
            AppSettings.Set("theme", Avalonia.Application.Current?.RequestedThemeVariant?.Key.ToString() ?? "Default");
    }
    private static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";
    private static ProcessStartInfo Info(string executable, string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }
    private static Process Start(string executable, string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new IOException(Strings.Setup_StartFailed);
    }
}
