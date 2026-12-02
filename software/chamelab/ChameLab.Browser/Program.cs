using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;
using ReactiveUI.Avalonia;
using ChameLab;
using ChameLab.Browser;
using ChameLab.Services;
using ChameLab.Transport;

internal sealed partial class Program
{
    private static Task Main(string[] args)
    {
        var store = new LocalStorageStore();
        DiagnosticLog.Initialize(store);
        BrowserSqliteRegistration.Register();
        AppServices.ExportLegacyBackup = BrowserSqliteRegistration.ExportLegacyLocalStorageBackup;
        // Web Serial (navigator.serial) reaches USB-serial devices from the page, and Web
        // Bluetooth (navigator.bluetooth, where the browser has it) nearby ones over BLE;
        // TCP is added automatically for a USB-serial→TCP bridge.
        var bluetooth = WebBluetoothInterop.IsAvailable();
        var scanners = new List<ITransportScanner> { new WebSerialScanner() };
        if (bluetooth) scanners.Add(new WebBluetoothScanner());
        // Firmware reaches the bootloader over the same APIs, once the user picks it in the chooser.
        var dfu = new List<IDfuLocator> { new WebSerialDfuLocator() };
        if (bluetooth) dfu.Add(new WebBluetoothDfuLocator());
        AppServices.Register(scanners, store, dfu: dfu, feedback: new WebFeedbackPlayer(),
            hardnested: new WebHardnestedEngine(), keyRecovery: new WebKeyRecoveryEngine(),
            wakeLock: new WakeLockService(WebWakeLock.AcquireAsync),
            qrCamera: WebQrCamera.IsAvailable() ? new WebQrCamera() : null);
        // main.js passes the address the app was opened with: a shared card's link (#card=…) opens the card.
        if (args.Length > 0 && ChameLab.Models.CardQr.TryParse(args[0], out _)) AppLinks.Pending = args[0];

        return BuildAvaloniaApp()
            .WithInterFont()
            .WithCjkFonts()
            .UseReactiveUI(_ => { })
            // Warm up the JS modules now so the first Rescan or Pair over Bluetooth click spends its
            // (time-limited) user-activation on the chooser, not the import.
            .AfterSetup(builder =>
            {
                _ = WebSerialInterop.EnsureModuleAsync();
                if (bluetooth) _ = WebBluetoothInterop.EnsureModuleAsync();
                _ = WebFeedbackInterop.EnsureModuleAsync();
                _ = WebHistoryGuard.InstallAsync();
            })
            // NOTE: Avalonia DevTools is not WebAssembly-safe (uses System.Diagnostics.Process),
            // so it is intentionally not attached for the browser head.
            .StartBrowserAppAsync("out");
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>();
}
