using Android.App;
using Android.Content;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Threading;
using ReactiveUI.Avalonia;
using ChameLab.Mobile;
using ChameLab.Services;
using ChameLab.Transport;
using System;
using System.Text;

namespace ChameLab.Android
{
    [Application]
    public class Application : AvaloniaAndroidApplication<App>
    {
        protected Application(nint javaReference, JniHandleOwnership transfer) : base(javaReference, transfer)
        {
        }

        public override void OnCreate()
        {
            DiagnosticLog.Initialize(new FileKeyValueStore(NoBackupFilesDir?.AbsolutePath), GetProcessExitHistory);
            AndroidEnvironment.UnhandledExceptionRaiser += (_, e) =>
                DiagnosticLog.Record("Unhandled .NET exception at the Android boundary", e.Exception);
            var pid = global::Android.OS.Process.MyPid();
            var sdk = (int)global::Android.OS.Build.VERSION.SdkInt;
            DiagnosticLog.Record($"Android process | PID {pid} | API {sdk}");
            base.OnCreate();
        }

        private string GetProcessExitHistory()
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(30))
                return "Android process exit history requires Android 11 or later.";
            if (GetSystemService(Context.ActivityService) is not ActivityManager manager)
                return "Android process exit history is unavailable.";

            var report = new StringBuilder("Recent Android process exits (newest first)\n");
            var exits = manager.GetHistoricalProcessExitReasons(PackageName, 0, 8);
            if (exits.Count == 0) report.AppendLine("No process exits reported by Android.");
            foreach (var exit in exits)
            {
                using (exit)
                {
                    var timestamp = DateTimeOffset.FromUnixTimeMilliseconds(exit.Timestamp);
                    var reason = (ApplicationExitInfoReason)exit.Reason;
                    report.AppendLine(FormattableString.Invariant(
                        $"[{timestamp:O}] PID {exit.Pid} | {reason} | status {exit.Status} | importance {exit.Importance} | PSS {exit.Pss} kB | RSS {exit.Rss} kB"));
                }
            }
            return report.ToString();
        }

        protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        {
            Sqlite.NativeSqliteRegistration.Register();
            AppUpdateService.UpdatedByStore = InstallerPackage() == "com.android.vending";
            var usb = new AndroidUsbCdcHost();
            AppServices.Register(new ITransportScanner[] { new UsbCdcScanner(usb), new BleScanner() },
                dfu: new IDfuLocator[] { new UsbCdcDfuLocator(usb), new BleDfuLocator() },
                feedback: new AndroidFeedbackPlayer(), hardnested: new ManagedHardnestedEngine(),
                wakeLock: new WakeLockService(AndroidWakeLock.AcquireAsync), qrCamera: new AndroidQrCamera());
            Sync.SyncService.MulticastLock = AndroidMulticast.Set;
            Sync.SyncService.DefaultDeviceName = global::Android.OS.Build.Model ?? "Android";
            // Inertial scroll steps run at input priority. Shorten the wait for input while
            // Avalonia is continuously rendering, so fewer steps are delayed into one jump.
            return base.CustomizeAppBuilder(builder)
                .With(new DispatcherOptions { InputStarvationTimeout = TimeSpan.FromMilliseconds(50) })
                .WithInterFont()
                .UseReactiveUI(_ => { });
        }

        /// <summary>The package that installed the app: com.android.vending for Google Play, null for an APK installed by hand.</summary>
        private string? InstallerPackage()
        {
            try
            {
                var packageName = PackageName!;
                return System.OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? PackageManager!.GetInstallSourceInfo(packageName).InstallingPackageName
#pragma warning disable CA1422 // the only way before Android 11
                    : PackageManager!.GetInstallerPackageName(packageName);
#pragma warning restore CA1422
            }
            catch (System.Exception)
            {
                return null;
            }
        }
    }
}
