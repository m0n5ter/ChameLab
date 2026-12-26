using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Webkit;
using AndroidX.Core.View;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChameLab.Services;

namespace ChameLab.Android;

[Activity(
    Label = "ChameLab",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    // Request resize instead of panning. MainView handles any remaining keyboard overlap.
    WindowSoftInputMode = SoftInput.AdjustResize,
    // Rotation, split screen and a keyboard coming or going resize the view instead of recreating
    // the activity, which would drop the connection and whatever is open.
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode
                           | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize
                           | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.Navigation)]
public class MainActivity : AvaloniaMainActivity
{
    private const int BlePermissionRequest = 1001;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Use Avalonia's inset manager so safe-area padding also works before Android 15.
        if (Content is Visual view && TopLevel.GetTopLevel(view)?.InsetsManager is { } insets)
            insets.DisplayEdgeToEdgePreference = true;

        if (FindViewById<ViewGroup>(global::Android.Resource.Id.Content)?.GetChildAt(0) is AvaloniaView host)
            ViewCompat.SetOnApplyWindowInsetsListener(host, new CaptionInsetsListener());

        AndroidWakeLock.Window = Window;
        AndroidQrCamera.Activity = this;
        // Back on the start screen would only move the task to the background (Android 12+).
        PlatformExit.Quit = Finish;
        RequestBlePermissions();
    }

    private sealed class CaptionInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(global::Android.Views.View? view, WindowInsetsCompat? insets)
        {
            if (view is not null && insets is not null)
            {
                // Avalonia handles these insets in the main view. Add only the extra space
                // occupied by Android's window caption in desktop windowing mode.
                var safeArea = insets.GetInsets(WindowInsetsCompat.Type.StatusBars() |
                    WindowInsetsCompat.Type.NavigationBars() | WindowInsetsCompat.Type.DisplayCutout());
                var caption = insets.GetInsets(WindowInsetsCompat.Type.CaptionBar());
                if (safeArea is not null && caption is not null)
                {
                    var left = Math.Max(0, caption.Left - safeArea.Left);
                    var top = Math.Max(0, caption.Top - safeArea.Top);
                    var right = Math.Max(0, caption.Right - safeArea.Right);
                    var bottom = Math.Max(0, caption.Bottom - safeArea.Bottom);
                    if (view.PaddingLeft != left || view.PaddingTop != top ||
                        view.PaddingRight != right || view.PaddingBottom != bottom)
                        view.SetPadding(left, top, right, bottom);
                }
            }

            return ViewCompat.OnApplyWindowInsets(view, insets);
        }
    }

    protected override void OnDestroy()
    {
        // Only drop the hook if a newer activity hasn't already set its own.
        if (PlatformExit.Quit?.Target == this) PlatformExit.Quit = null;
        if (ReferenceEquals(AndroidWakeLock.Window, Window)) AndroidWakeLock.Window = null;
        if (ReferenceEquals(AndroidQrCamera.Activity, this)) AndroidQrCamera.Activity = null;
        base.OnDestroy();
    }

    protected override void OnResume()
    {
        base.OnResume();
        WatchSurface();
    }

    public override void StartActivityForResult(Intent? intent, int requestCode)
    {
        base.StartActivityForResult(PrepareSavePicker(intent), requestCode);
    }

    private Intent? PrepareSavePicker(Intent? intent)
    {
        var picker = intent;
        if (intent?.Action == Intent.ActionChooser)
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                picker = intent.GetParcelableExtra(Intent.ExtraIntent, Java.Lang.Class.FromType(typeof(Intent))) as Intent;
            else
            {
#pragma warning disable CA1422 // The typed overload is only available from Android 13.
                picker = intent.GetParcelableExtra(Intent.ExtraIntent) as Intent;
#pragma warning restore CA1422
            }
        }
        if (picker?.Action != Intent.ActionCreateDocument) return intent;

        // Avalonia sets "*/*" on ActionCreateDocument, which fails Android's MIME/extension
        // check in FileUtils.buildUniqueFile and turns duplicates into "name.ext (1)".
        // Match the MIME type Android's own MimeTypeMap derives for the title extension so
        // duplicates become "name (1).ext" for both known and custom extensions.
        if (string.IsNullOrWhiteSpace(picker.Type) || picker.Type == "*/*")
            picker.SetType(ResolveSaveMimeType(picker.GetStringExtra(Intent.ExtraTitle)));

        // Some OEM file managers handle Avalonia's chooser but return a FileProvider URI
        // with only read access. Use the system DocumentsUI save activity when available.
        // Keep Avalonia's request code and result handling, including cancellation.
        picker.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        var handlers = PackageManager?.QueryIntentActivities(picker, PackageInfoFlags.MatchDefaultOnly);
        if (handlers is not null)
            foreach (var handler in handlers)
            {
                var activity = handler.ActivityInfo;
                if (activity?.PackageName is not ("com.android.documentsui" or "com.google.android.documentsui")
                    || activity.Name is null || !activity.Exported || !activity.Enabled
                    || activity.ApplicationInfo is not { } app
                    || (app.Flags & (ApplicationInfoFlags.System | ApplicationInfoFlags.UpdatedSystemApp)) == 0)
                    continue;
                return picker.SetComponent(new ComponentName(activity.PackageName, activity.Name));
            }

        // Devices without DocumentsUI still use the normal chooser with explicit write access.
        if (intent?.Action == Intent.ActionChooser)
        {
            intent.PutExtra(Intent.ExtraIntent, picker);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission);
        }
        return intent;
    }

    private static string ResolveSaveMimeType(string? title)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            var dot = title.LastIndexOf('.');
            if (dot > 0 && dot < title.Length - 1)
            {
                var ext = title[(dot + 1)..].ToLowerInvariant();
                var mime = MimeTypeMap.Singleton?.GetMimeTypeFromExtension(ext);
                if (!string.IsNullOrWhiteSpace(mime))
                    return mime;
            }
        }
        return "application/octet-stream";
    }

    // ---- Layout after another activity covered the app ----------------------------------------

    private SurfaceView? _watchedSurface;
    private SurfaceWatcher? _surfaceWatcher;

    /// <summary>
    /// While another activity covers the app (the QR scanner, a file picker), Avalonia's surface is
    /// gone and it lays the view out at 1×1 pixel, so whatever changes meanwhile (a card scanned from
    /// a QR code) is measured at no width. When the surface comes back, Avalonia measures the view
    /// again, but a control measured anew whose place didn't change is not arranged again: its
    /// children keep the places of the squeezed layout, drawn over each other. So each time the
    /// surface gets its size, the whole view is invalidated, measure and arrange.
    /// </summary>
    private void WatchSurface()
    {
        if (_watchedSurface is { Handle: not 0 }) return;
        _watchedSurface = FindSurface(Window?.DecorView);
        _surfaceWatcher ??= new SurfaceWatcher(() => Dispatcher.UIThread.Post(RefreshView, DispatcherPriority.Render));
        _watchedSurface?.Holder?.AddCallback(_surfaceWatcher);
    }

    private static SurfaceView? FindSurface(global::Android.Views.View? view)
    {
        if (view is SurfaceView surface) return surface;
        if (view is not ViewGroup group) return null;
        for (var i = 0; i < group.ChildCount; i++)
            if (FindSurface(group.GetChildAt(i)) is { } found)
                return found;
        return null;
    }

    private sealed class SurfaceWatcher(Action changed) : Java.Lang.Object, ISurfaceHolderCallback
    {
        public void SurfaceChanged(ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height) =>
            changed();

        public void SurfaceCreated(ISurfaceHolder holder) { }

        public void SurfaceDestroyed(ISurfaceHolder holder) { }
    }

    private void RefreshView()
    {
        if (Content is not Visual view) return;
        var root = (Visual?)TopLevel.GetTopLevel(view) ?? view;
        foreach (var visual in root.GetSelfAndVisualDescendants())
            if (visual is Layoutable layoutable) layoutable.InvalidateMeasure();
    }

    private void RequestBlePermissions()
    {
        var needed = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(31))
        {
            needed.Add(global::Android.Manifest.Permission.BluetoothScan);
            needed.Add(global::Android.Manifest.Permission.BluetoothConnect);
        }
        else
        {
            needed.Add(global::Android.Manifest.Permission.AccessFineLocation);
        }

        var toRequest = new List<string>();
        foreach (var p in needed)
            if (CheckSelfPermission(p) != Permission.Granted)
                toRequest.Add(p);

        if (toRequest.Count > 0)
            RequestPermissions(toRequest.ToArray(), BlePermissionRequest);
    }
}
