using System;
using System.IO;
using ChameLab.Desktop;
using Microsoft.Win32;
using Xunit;

namespace ChameLab.Tests;

public sealed class WindowsInstallerTests
{
    [Fact]
    public void TryParseSilentInstallArgsHandlesInnoCompatibleFlags()
    {
        var defaultDir = Path.Combine(Path.GetTempPath(), "ChameLabDefault");

        Assert.False(WindowsInstaller.TryParseSilentInstallArgs(["--run-portable"], defaultDir, out var none));
        Assert.Null(none);

        Assert.True(WindowsInstaller.TryParseSilentInstallArgs(
            ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART"],
            defaultDir,
            out var defaults));
        Assert.NotNull(defaults);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultDir)), defaults.InstallDirectory);
        Assert.True(defaults.DesktopShortcut);
        Assert.Null(defaults.LogPath);

        var customDir = Path.Combine(Path.GetTempPath(), "Custom ChameLab Dir");
        var logFile = Path.Combine(Path.GetTempPath(), "install.log");
        Assert.True(WindowsInstaller.TryParseSilentInstallArgs(
            ["/VERYSILENT", $"/DIR=\"{customDir}\"", "/TASKS=", $"/LOG=\"{logFile}\""],
            defaultDir,
            out var noShortcut));
        Assert.NotNull(noShortcut);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(customDir)), noShortcut.InstallDirectory);
        Assert.False(noShortcut.DesktopShortcut);
        Assert.Equal(logFile, noShortcut.LogPath);

        Assert.True(WindowsInstaller.TryParseSilentInstallArgs(
            ["--install-silent", "/TASKS=desktopicon"],
            defaultDir,
            out var withShortcut));
        Assert.NotNull(withShortcut);
        Assert.True(withShortcut.DesktopShortcut);
    }

    [Fact]
    public void InstallAndUninstallRoundTripWorksOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;

        var root = Path.Combine(Path.GetTempPath(), "chamelab-win-installer-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source");
        var installDir = Path.Combine(root, "install", "Custom ChameLab");
        var startMenuRoot = Path.Combine(root, "startmenu");
        var desktopDir = Path.Combine(root, "desktop");
        var registryKey = @"Software\ChameLab.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(installDir);
            Directory.CreateDirectory(Path.Combine(startMenuRoot, "ChameLab"));
            var sourceExe = Path.Combine(sourceDir, "ChameLab.exe");
            File.WriteAllBytes(sourceExe, [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00]);

            // Simulate leftover files from an older Inno Setup installation.
            File.WriteAllText(Path.Combine(installDir, ".chamelab-installation"), "legacy");
            File.WriteAllText(Path.Combine(installDir, "unins000.exe"), "legacy");
            File.WriteAllText(Path.Combine(installDir, "unins000.dat"), "legacy");
            File.WriteAllText(Path.Combine(installDir, "unrelated.txt"), "keep me");
            File.WriteAllText(Path.Combine(startMenuRoot, "ChameLab", "Legacy Uninstall ChameLab.lnk"), "legacy");

            using (var seed = Registry.CurrentUser.CreateSubKey(registryKey, writable: true))
                seed?.SetValue("ChameLabNativeUninstaller", Path.Combine(installDir, "unins000.exe"));

            WindowsInstaller.Install(
                sourceExe,
                installDir,
                desktopShortcut: true,
                version: "2.1.98-dev.1",
                startMenuRoot: startMenuRoot,
                desktopDirectory: desktopDir,
                registryKeyPath: registryKey);

            var installedExe = Path.Combine(installDir, "ChameLab.exe");
            Assert.True(File.Exists(installedExe));
            Assert.Equal(File.ReadAllBytes(sourceExe), File.ReadAllBytes(installedExe));
            Assert.False(File.Exists(Path.Combine(installDir, ".chamelab-installation")));
            Assert.False(File.Exists(Path.Combine(installDir, "unins000.exe")));
            Assert.False(File.Exists(Path.Combine(installDir, "unins000.dat")));
            Assert.False(File.Exists(Path.Combine(startMenuRoot, "ChameLab", "Legacy Uninstall ChameLab.lnk")));

            var startMenuLink = Path.Combine(startMenuRoot, "ChameLab", "ChameLab.lnk");
            var uninstallLink = Path.Combine(startMenuRoot, "ChameLab", "Uninstall ChameLab.lnk");
            var desktopLink = Path.Combine(desktopDir, "ChameLab.lnk");
            Assert.True(File.Exists(startMenuLink));
            Assert.True(File.Exists(uninstallLink));
            Assert.True(File.Exists(desktopLink));

            var (appTarget, appArgs) = WindowsInstaller.ReadShortcut(startMenuLink);
            Assert.Equal(installedExe, appTarget, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(string.Empty, appArgs);

            var (uninstTarget, uninstArgs) = WindowsInstaller.ReadShortcut(uninstallLink);
            Assert.Equal(installedExe, uninstTarget, StringComparer.OrdinalIgnoreCase);
            Assert.Equal("--uninstall", uninstArgs);

            var (deskTarget, deskArgs) = WindowsInstaller.ReadShortcut(desktopLink);
            Assert.Equal(installedExe, deskTarget, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(string.Empty, deskArgs);

            using (var reg = Registry.CurrentUser.OpenSubKey(registryKey))
            {
                Assert.NotNull(reg);
                Assert.Equal("ChameLab", reg.GetValue("DisplayName"));
                Assert.Equal("2.1.98-dev.1", reg.GetValue("DisplayVersion"));
                Assert.Equal("m0n5ter", reg.GetValue("Publisher"));
                Assert.Equal(installDir, reg.GetValue("InstallLocation"));
                Assert.Equal($"\"{installedExe}\" --uninstall", reg.GetValue("UninstallString"));
                Assert.Equal($"\"{installedExe}\" --uninstall --silent", reg.GetValue("QuietUninstallString"));
                Assert.Null(reg.GetValue("ChameLabNativeUninstaller"));
            }

            WindowsInstaller.Uninstall(
                installedExe,
                startMenuRoot: startMenuRoot,
                desktopDirectory: desktopDir,
                registryKeyPath: registryKey);

            Assert.False(File.Exists(installedExe));
            Assert.True(File.Exists(Path.Combine(installDir, "unrelated.txt")));
            Assert.False(Directory.Exists(Path.Combine(startMenuRoot, "ChameLab")));
            Assert.False(File.Exists(desktopLink));
            using (var regAfter = Registry.CurrentUser.OpenSubKey(registryKey))
                Assert.Null(regAfter);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(registryKey, throwOnMissingSubKey: false);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
