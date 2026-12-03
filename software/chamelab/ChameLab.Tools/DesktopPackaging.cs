using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChameLab.Tools;

/// <summary>Packages the app payload and the universal launcher using native OS tools.</summary>
internal static partial class DesktopPackaging
{
    private const string BundleId = "io.github.m0n5ter.chamelab";

    [GeneratedRegex(@"\A(?<base>\d+\.\d+\.\d+)(?:-dev\.(?<dev>\d+))?\z")]
    private static partial Regex VersionPattern();

    public static async Task Universal(string root, string rid, string version, string source, string output)
    {
        var match = VersionPattern().Match(version);
        if (!match.Success) throw new ArgumentException("Expected MAJOR.MINOR.PATCH[-dev.N].");
        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        if (rid == "win-x64" && OperatingSystem.IsWindows())
            File.Copy(Path.Combine(source, "ChameLab.Desktop.exe"), Path.Combine(output, "chamelab-win-x64.exe"), true);
        else if (rid == "linux-x64" && OperatingSystem.IsLinux())
        {
            var file = Path.Combine(output, "chamelab-linux-x64.run");
            File.Copy(Path.Combine(source, "ChameLab.Desktop"), file, true);
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        else if (rid is "osx-arm64" or "osx-x64" && OperatingSystem.IsMacOS())
        {
            var stage = Path.Combine(Path.GetTempPath(), "chamelab-universal-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                var payload = Path.Combine(stage, "publish");
                CopyTree(source, payload);
                File.Move(Path.Combine(payload, "ChameLab.Desktop"), Path.Combine(payload, "ChameLab"));
                var packages = Path.Combine(stage, "unused-package");
                Directory.CreateDirectory(packages);
                await Mac(root, rid, version, match, payload, packages, stage);
                var app = Path.Combine(stage, "root/ChameLab.app");
                File.Delete(Path.Combine(app, "Contents/Resources/.chamelab-installation"));
                var info = Path.Combine(app, "Contents/Info.plist");
                File.WriteAllText(info, File.ReadAllText(info).Replace("<string>" + BundleId + "</string>", "<string>" + BundleId + ".setup</string>"));
                await Program.Run("codesign", ["--force", "--sign", "-", "--timestamp=none", app]);
                await Program.Run("codesign", ["--verify", "--deep", "--strict", app]);
                await Program.Run("hdiutil", ["create", "-volname", "ChameLab", "-srcfolder", Path.Combine(stage, "root"),
                    "-format", "UDZO", "-ov", Path.Combine(output, $"chamelab-{rid}.dmg")]);
            }
            finally { Directory.Delete(stage, true); }
        }
        else throw new ArgumentException("Package on the target OS: " + rid);
    }

    public static async Task Run(string root, string rid, string version, string source, string output)
    {
        var match = VersionPattern().Match(version);
        if (!match.Success) throw new ArgumentException("Expected MAJOR.MINOR.PATCH[-dev.N].");
        if (!(rid == "win-x64" && OperatingSystem.IsWindows()
            || rid == "linux-x64" && OperatingSystem.IsLinux()
            || rid is "osx-arm64" or "osx-x64" && OperatingSystem.IsMacOS()))
            throw new ArgumentException("Package on the target OS: " + rid);
        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output);
        var executable = rid == "win-x64" ? "ChameLab.exe" : "ChameLab";
        if (!File.Exists(Path.Combine(source, executable))) throw new FileNotFoundException(executable, source);
        // Output and staging must never become part of the application payload.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (output.Equals(source, comparison) || output.StartsWith(Path.TrimEndingDirectorySeparator(source) + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException("Output must be outside the publish directory.");
        Directory.CreateDirectory(output);
        var stage = Path.Combine(Path.GetTempPath(), "chamelab-package-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            if (rid == "win-x64") await Windows(root, version, match.Groups["base"].Value, source, output, stage);
            else if (rid == "linux-x64") await Linux(root, version, source, output, stage);
            else await Mac(root, rid, version, match, source, output, stage);
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    private static async Task Windows(string root, string version, string numeric, string source, string output, string stage)
    {
        var marker = Path.Combine(stage, "installed");
        Write(marker, "windows\n" + version);
        var compiler = Environment.GetEnvironmentVariable("ISCC_PATH");
        if (string.IsNullOrEmpty(compiler))
        {
            compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Inno Setup 6", "ISCC.exe");
            if (!File.Exists(compiler)) compiler = "ISCC.exe";
        }
        Console.WriteLine(await Program.Run(compiler,
            ["/Qp", "/DAppVersion=" + version, "/DNumericVersion=" + numeric,
             "/DRepoRoot=" + root, "/DPublishDir=" + source, "/DOutputDir=" + output,
             "/DInstallMarker=" + marker,
             Path.Combine(root, "software/chamelab/ChameLab.Desktop/Packaging/windows.iss")]));
    }

    private static async Task Mac(string root, string rid, string version, Match match, string source, string output, string stage)
    {
        var payload = Path.Combine(stage, "root");
        var app = Path.Combine(payload, "ChameLab.app");
        var contents = Path.Combine(app, "Contents");
        var binaries = Path.Combine(contents, "MacOS");
        CopyTree(source, binaries);
        var resources = Path.Combine(contents, "Resources");
        Directory.CreateDirectory(resources);
        // Contents/MacOS is reserved for signed code; installation metadata is a resource.
        Write(Path.Combine(resources, ".chamelab-installation"), "pkg\n" + version);
        File.Copy(Path.Combine(root, "LICENSE"), Path.Combine(resources, "LICENSE"));
        var iconset = Path.Combine(stage, "ChameLab.iconset");
        Directory.CreateDirectory(iconset);
        // sips reads the existing application icon; no second icon artwork to maintain.
        var icon = Path.Combine(root, "software/chamelab/ChameLab/Assets/chameleon.ico");
        foreach (var size in new[] { 16, 32, 128, 256, 512 })
        {
            foreach (var scale in new[] { 1, 2 })
                await Program.Run("sips", ["-s", "format", "png", "-z", (size * scale).ToString(CultureInfo.InvariantCulture),
                    (size * scale).ToString(CultureInfo.InvariantCulture), icon, "--out",
                    Path.Combine(iconset, $"icon_{size}x{size}{(scale == 2 ? "@2x" : "")}.png")]);
        }
        await Program.Run("iconutil", ["-c", "icns", iconset, "-o", Path.Combine(resources, "ChameLab.icns")]);
        Write(Path.Combine(contents, "Info.plist"), $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0"><dict>
              <key>CFBundleIdentifier</key><string>{{BundleId}}</string>
              <key>CFBundleName</key><string>ChameLab</string>
              <key>CFBundleDisplayName</key><string>ChameLab</string>
              <key>CFBundleExecutable</key><string>ChameLab</string>
              <key>CFBundlePackageType</key><string>APPL</string>
              <key>CFBundleIconFile</key><string>ChameLab.icns</string>
              <key>CFBundleShortVersionString</key><string>{{match.Groups["base"].Value}}</string>
              <key>CFBundleVersion</key><string>{{match.Groups["base"].Value}}</string>
              <key>ChameLabVersion</key><string>{{version}}</string>
              <key>LSMinimumSystemVersion</key><string>15.0</string>
              <key>NSHighResolutionCapable</key><true/>
            </dict></plist>
            """);
        await Program.Run("chmod", ["755", Path.Combine(binaries, "ChameLab")]);
        // NativeAOT executables already have an ad-hoc signature. Sign copied native code
        // first, then the finished bundle so Launch Services sees a consistent application.
        foreach (var library in Directory.GetFiles(binaries, "*.dylib", SearchOption.AllDirectories))
            await Program.Run("codesign", ["--force", "--sign", "-", "--timestamp=none", library]);
        await Program.Run("codesign", ["--force", "--sign", "-", "--timestamp=none", app]);
        await Program.Run("codesign", ["--verify", "--deep", "--strict", app]);
        var components = Path.Combine(stage, "components.plist");
        Write(components, """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><array><dict>
              <key>RootRelativeBundlePath</key><string>ChameLab.app</string>
              <key>BundleIsRelocatable</key><false/>
              <key>BundleIsVersionChecked</key><false/>
              <key>BundleHasStrictIdentifier</key><true/>
              <key>BundleOverwriteAction</key><string>upgrade</string>
            </dict></array></plist>
            """);
        // The package receipt has the full dev counter; the app's marketing version is numeric.
        var packageVersion = match.Groups["base"].Value + "." + (match.Groups["dev"].Success ? match.Groups["dev"].Value : "0");
        var component = Path.Combine(stage, "ChameLab-component.pkg");
        await Program.Run("pkgbuild", ["--root", payload, "--identifier", BundleId, "--version", packageVersion,
            "--install-location", "/Applications", "--component-plist", components, "--ownership", "recommended", component]);
        await Program.Run("pkgutil", ["--payload-files", component]);
        var distribution = Path.Combine(stage, "Distribution.xml");
        Write(distribution, $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <installer-gui-script minSpecVersion="2">
              <title>ChameLab {{version}}</title>
              <license file="LICENSE.txt" mime-type="text/plain"/>
              <options customize="never" require-scripts="false" hostArchitectures="{{(rid == "osx-arm64" ? "arm64" : "x86_64")}}"/>
              <volume-check script="true"><allowed-os-versions><os-version min="15.0"/></allowed-os-versions></volume-check>
              <domains enable_anywhere="false" enable_currentUserHome="false" enable_localSystem="true"/>
              <choices-outline><line choice="default"/></choices-outline>
              <choice id="default" visible="false"><pkg-ref id="{{BundleId}}"/></choice>
              <pkg-ref id="{{BundleId}}" version="{{packageVersion}}" onConclusion="none">ChameLab-component.pkg</pkg-ref>
              <pkg-ref id="{{BundleId}}"><must-close><app id="{{BundleId}}"/></must-close></pkg-ref>
            </installer-gui-script>
            """);
        var installerResources = Path.Combine(stage, "installer-resources");
        Directory.CreateDirectory(installerResources);
        File.Copy(Path.Combine(root, "LICENSE"), Path.Combine(installerResources, "LICENSE.txt"));
        var package = Path.Combine(output, $"chamelab-{rid}.pkg");
        await Program.Run("productbuild", ["--distribution", distribution, "--resources", installerResources, "--package-path", stage, package]);
        Console.WriteLine("Packaged " + package);
    }

    private static async Task Linux(string root, string version, string source, string output, string stage)
    {
        var payload = Path.Combine(stage, "root");
        var binaries = Path.Combine(payload, "opt/chamelab");
        CopyTree(source, binaries);
        Write(Path.Combine(binaries, ".chamelab-installation"), "deb\n" + version);
        await Program.Run("chmod", ["755", Path.Combine(binaries, "ChameLab")]);
        Write(Path.Combine(payload, "usr/share/applications/io.github.m0n5ter.chamelab.desktop"), """
            [Desktop Entry]
            Type=Application
            Name=ChameLab
            Comment=ChameleonUltra and ChameleonLite RFID/NFC tools
            Exec=/opt/chamelab/ChameLab
            TryExec=/opt/chamelab/ChameLab
            Icon=io.github.m0n5ter.chamelab
            Terminal=false
            Categories=Utility;Electronics;
            StartupWMClass=ChameLab
            """);
        Copy(root, "website/chamelab-mark.svg", payload, "usr/share/icons/hicolor/scalable/apps/io.github.m0n5ter.chamelab.svg");
        Copy(root, "LICENSE", payload, "usr/share/doc/chamelab/copyright");
        // uaccess grants the active desktop user access on both Debian and Fedora; the
        // Debian-specific dialout group is unnecessary and may not exist on RPM systems.
        Write(Path.Combine(payload, "usr/lib/udev/rules.d/70-chamelab.rules"),
            File.ReadAllText(Path.Combine(root, "resource/driver/70-chameleon-usb-device.rules"))
                .Replace(", GROUP=\"dialout\"", ""));
        var reloadRules = """
            set -e
            if command -v udevadm >/dev/null 2>&1; then
              udevadm control --reload-rules || true
              udevadm trigger --subsystem-match=tty || true
            fi
            """;
        var deb = Path.Combine(stage, "deb");
        CopyTree(payload, deb);
        var control = Path.Combine(deb, "DEBIAN");
        Directory.CreateDirectory(control);
        // dev.N follows its base release throughout ChameLab, so + (not ~) preserves that order.
        var linuxVersion = version.Replace("-dev.", "+dev.");
        var symbols = await Program.Run("objdump", ["-T", Path.Combine(binaries, "ChameLab")]);
        var glibc = Regex.Matches(symbols, @"GLIBC_(\d+\.\d+)")
            .Select(m => Version.Parse(m.Groups[1].Value)).Order().Last();
        Write(Path.Combine(control, "control"), $$"""
            Package: chamelab
            Version: {{linuxVersion}}
            Section: utils
            Priority: optional
            Architecture: amd64
            Maintainer: ChameLab <chamelab@users.noreply.github.com>
            Homepage: https://m0n5ter.github.io/ChameLab/
            Depends: libc6 (>= {{glibc}}), libgcc-s1, libstdc++6, zlib1g, libssl3t64 | libssl3, libicu78 | libicu77 | libicu76 | libicu74 | libicu72 | libicu70, libfontconfig1, libx11-6, libice6, libsm6, libxcb1, libxext6, libxrender1, libxrandr2, libxi6, libxcursor1, libglib2.0-0t64 | libglib2.0-0, libudev1, pkexec
            Description: ChameleonUltra and ChameleonLite RFID/NFC tools
             Read, emulate and manage cards, dictionaries and device firmware.
            """);
        foreach (var script in new[] { "postinst", "postrm" })
        {
            Write(Path.Combine(control, script), "#!/bin/sh\n" + reloadRules);
            await Program.Run("chmod", ["755", Path.Combine(control, script)]);
        }
        var debFile = Path.Combine(output, "chamelab-linux-x64.deb");
        await Program.Run("dpkg-deb", ["--build", "--root-owner-group", deb, debFile]);
        Console.WriteLine(await Program.Run("dpkg-deb", ["--info", debFile]));
        var rpm = Path.Combine(stage, "rpm");
        Write(Path.Combine(binaries, ".chamelab-installation"), "rpm\n" + version);
        foreach (var directory in new[] { "BUILD", "BUILDROOT", "RPMS", "SOURCES", "SPECS", "SRPMS" })
            Directory.CreateDirectory(Path.Combine(rpm, directory));
        var spec = Path.Combine(rpm, "SPECS/chamelab.spec");
        // Keep RPM's native ELF dependency scan; embedded native libraries also need the
        // explicit GUI/system dependencies below. Disable stripping of the published payload.
        Write(spec, $$"""
            %global __os_install_post %{nil}
            %global debug_package %{nil}
            Name: chamelab
            Version: {{linuxVersion}}
            Release: 1
            Summary: ChameleonUltra and ChameleonLite RFID/NFC tools
            License: GPL-3.0-or-later
            URL: https://m0n5ter.github.io/ChameLab/
            BuildArch: x86_64
            AutoProv: no
            Requires: fontconfig, libX11, libICE, libSM, libxcb, libXext, libXrender, libXrandr, libXi, libXcursor, glib2, libicu, openssl-libs, systemd-libs, zlib, polkit
            %description
            Read, emulate and manage cards, dictionaries and device firmware.
            %install
            mkdir -p "%{buildroot}"
            cp -a "%{payload}/." "%{buildroot}/"
            %post
            {{reloadRules}}
            %postun
            {{reloadRules}}
            %files
            %defattr(-,root,root,-)
            /opt/chamelab
            /usr/share/applications/io.github.m0n5ter.chamelab.desktop
            /usr/share/icons/hicolor/scalable/apps/io.github.m0n5ter.chamelab.svg
            %dir /usr/share/doc/chamelab
            %license /usr/share/doc/chamelab/copyright
            /usr/lib/udev/rules.d/70-chamelab.rules
            """);
        await Program.Run("rpmbuild", ["-bb", "--define", "_topdir " + rpm, "--define", "payload " + payload, spec]);
        var rpmFile = Path.Combine(output, "chamelab-linux-x64.rpm");
        File.Copy(Directory.GetFiles(Path.Combine(rpm, "RPMS"), "*.rpm", SearchOption.AllDirectories).Single(), rpmFile, overwrite: true);
        Console.WriteLine(await Program.Run("rpm", ["-qip", rpmFile]));
        Console.WriteLine($"Packaged {debFile} and {rpmFile}");
    }

    private static void Copy(string root, string source, string destination, string relative)
    {
        var path = Path.Combine(destination, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(Path.Combine(root, source), path);
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(target, File.GetUnixFileMode(file));
        }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.Replace("\r\n", "\n") + "\n", new UTF8Encoding(false));
    }
}
