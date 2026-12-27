using System;
using Foundation;
using Avalonia;
using Avalonia.iOS;
using Avalonia.Threading;
using ReactiveUI.Avalonia;
using ChameLab.Mobile;
using ChameLab.Services;

namespace ChameLab.iOS;

// The UIApplicationDelegate for the application. This class is responsible for launching the 
// User Interface of the application, as well as listening (and optionally responding) to 
// application events from iOS.
[Register("AppDelegate")]
#pragma warning disable CA1711 // Identifiers should not have incorrect suffix
public partial class AppDelegate : AvaloniaAppDelegate<App>
#pragma warning restore CA1711 // Identifiers should not have incorrect suffix
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        DiagnosticLog.Initialize(new FileKeyValueStore());
        Sqlite.NativeSqliteRegistration.Register();
        StorageService.PlatformOpenAsync = IosFilePicker.OpenAsync;
        AppServices.Register([new BleScanner()], dfu: [new BleDfuLocator()],
            feedback: new IosFeedbackPlayer(), hardnested: new ManagedHardnestedEngine(),
            wakeLock: new WakeLockService(IosWakeLock.AcquireAsync), qrCamera: new IosQrCamera());
        Sync.SyncService.LanDiscovery = () => new IosLanDiscovery();
        Sync.SyncService.DefaultDeviceName = UIKit.UIDevice.CurrentDevice.Name;
        return base.CustomizeAppBuilder(builder)
            .With(new DispatcherOptions { InputStarvationTimeout = TimeSpan.FromMilliseconds(50) })
            .WithInterFont()
            .UseReactiveUI(_ => { });
    }
}
