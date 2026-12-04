using ChameLab.Transport.Serial;
using System;
using System.Linq;
using System.Threading;
using Avalonia;
using ReactiveUI.Avalonia;
using ChameLab.Services;
using ChameLab.Transport;

namespace ChameLab.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--verify-setup-packages", var directory]) { DesktopSetup.VerifyPackages(directory); return; }
        if (args is ["--extract-setup-package", var output])
        {
            DesktopSetup.ExtractPackageAsync(output, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
            return;
        }
        if (args.Contains("--uninstall"))
        {
            try { DesktopUninstall.Start(args); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            return;
        }
        DesktopSetup.CleanCache();
        var showSetup = DesktopSetup.Configure(args);
        if (DesktopUninstall.Silent)
        {
            try { DesktopUninstall.ExecuteAsync(DesktopUninstall.RemoveData, CancellationToken.None).GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.Error.WriteLine(ex.Message); Environment.ExitCode = 1; }
            finally { DesktopUninstall.CleanHelper(); }
            return;
        }
        NativeLibraryBundle.EnsureExtracted(typeof(Program).Assembly, DesktopUninstall.NativeCacheDirectory);
        if (showSetup)
        {
            var setup = AppBuilder.Configure<SetupApplication>().UsePlatformDetect().WithInterFont();
            if (OperatingSystem.IsMacOS() && NativeLibraryBundle.TryGetLibraryPath("libAvaloniaNative.dylib") is { } native)
                setup = setup.With(new AvaloniaNativePlatformOptions { AvaloniaNativeLibraryPath = native });
            try { setup.StartWithClassicDesktopLifetime(args); }
            finally { DesktopUninstall.CleanHelper(); }
            return;
        }
        if (DesktopSetup.InstalledFormat is not null)
        {
            DesktopInstallation.UpdateAsync = DesktopSetup.ShowUpdateAsync;
            DesktopInstallation.Uninstall = DesktopUninstall.Open;
        }
        else if (DesktopSetup.HasPackages) DesktopInstallation.OpenSetup = DesktopSetup.OpenWizard;
        var background = Array.Exists(args, static arg => arg == Autostart.BackgroundArgument);
        using var singleInstance = SingleInstance.TryAcquire(activateExisting: !background);
        if (singleInstance is null) return;
        DiagnosticLog.Initialize(new FileKeyValueStore());
        singleInstance.Subscribe(App.ActivateDesktopAsync);
        DesktopHost.BringToFront = DesktopPlatform.BringToFront;
        DesktopHost.ShowTrayBalloon = DesktopPlatform.ShowTrayBalloon;

        ChameLab.Sqlite.NativeSqliteRegistration.Register();

        AppServices.Register(new ITransportScanner[] { new SerialScanner() }, dfu: new IDfuLocator[] { new SerialDfuLocator() },
            hardnested: new ManagedHardnestedEngine(), wakeLock: new WakeLockService(DesktopWakeLock.AcquireAsync));
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .UseReactiveUI(_ => { })
            .LogToTrace();
        if (OperatingSystem.IsMacOS() && NativeLibraryBundle.TryGetLibraryPath("libAvaloniaNative.dylib") is { } avaloniaNative)
            builder = builder.With(new AvaloniaNativePlatformOptions { AvaloniaNativeLibraryPath = avaloniaNative });
        return builder;
    }
}
