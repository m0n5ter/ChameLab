using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using ChameLab.Localization;
using ChameLab.Services;
using Foundation;
using UIKit;
using UniformTypeIdentifiers;

namespace ChameLab.iOS;

/// <summary>
/// Native iOS document picker for <see cref="StorageService"/>.
/// Uses <c>asCopy: true</c> so iOS downloads/materializes files from iCloud Drive and third-party
/// file providers into the app's temporary inbox before returning, reads the copy off the UI thread
/// through <see cref="NSFileCoordinator"/>, and keeps strong references to all UIKit delegates until
/// the picker finishes.
/// </summary>
internal static class IosFilePicker
{
    public static async Task<PickedFile?> OpenAsync(string title, int? maxBytes, string[] extensions,
        CancellationToken ct, string? sizeError)
    {
        ct.ThrowIfCancellationRequested();
        var url = Dispatcher.UIThread.CheckAccess()
            ? await PickUrlAsync(title, extensions, ct)
            : await Dispatcher.UIThread.InvokeAsync(() => PickUrlAsync(title, extensions, ct));
        if (url is null) return null;

        ct.ThrowIfCancellationRequested();
        var name = url.LastPathComponent;
        if (string.IsNullOrEmpty(name)) name = Path.GetFileName(url.Path) ?? "file";
        var data = await Task.Run(() => ReadUrl(url, maxBytes, sizeError, ct), ct);
        return new PickedFile(name, data);
    }

    private static async Task<NSUrl?> PickUrlAsync(string title, string[] extensions, CancellationToken ct)
    {
        var presenter = await WaitForPresenterAsync(ct);
        ct.ThrowIfCancellationRequested();

        var picker = new UIDocumentPickerViewController(ContentTypes(extensions), asCopy: true)
        {
            AllowsMultipleSelection = false,
            Title = title,
        };
        var tcs = new TaskCompletionSource<NSUrl?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var docDelegate = new DocumentDelegate(url => tcs.TrySetResult(url));
        picker.Delegate = docDelegate;

        var presentationController = picker.PresentationController;
        PresentationDelegate? presentationDelegate = null;
        if (presentationController is not null)
        {
            presentationDelegate = new PresentationDelegate(() => tcs.TrySetResult(null));
            presentationController.Delegate = presentationDelegate;
        }

        using var reg = ct.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (picker.PresentingViewController is not null)
                picker.DismissViewController(true, null);
            tcs.TrySetCanceled(ct);
        }));

        DiagnosticLog.Record("iOS file picker opened");
        presenter.PresentViewController(picker, true, null);
        _ = WatchPresentationAsync(picker, tcs);

        try
        {
            var url = await tcs.Task;
            DiagnosticLog.Record(url is null ? "iOS file picker cancelled" : "iOS file picker selected file");
            return url;
        }
        finally
        {
            GC.KeepAlive(docDelegate);
            GC.KeepAlive(presentationDelegate);
            GC.KeepAlive(presentationController);
            GC.KeepAlive(picker);
        }
    }

    private static async Task WatchPresentationAsync(UIDocumentPickerViewController picker, TaskCompletionSource<NSUrl?> tcs)
    {
        await Task.Delay(400);
        if (tcs.Task.IsCompleted) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!tcs.Task.IsCompleted && picker.PresentingViewController is null && !picker.IsBeingPresented)
            {
                DiagnosticLog.Record("iOS file picker presentation was not active");
                tcs.TrySetResult(null);
            }
        });
    }

    private static async Task<UIViewController> WaitForPresenterAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var top = TopViewController();
            if (top is not null && !top.IsBeingPresented && !top.IsBeingDismissed
                && top.PresentedViewController is null)
                return top;
            await Task.Delay(50, ct);
        }
        return TopViewController() ?? throw new InvalidOperationException(Strings.Storage_NoWindow);
    }

    private static UIViewController? TopViewController()
    {
        var windows = UIApplication.SharedApplication.ConnectedScenes
            .OfType<UIWindowScene>()
            .SelectMany(s => s.Windows)
            .ToArray();
        var window = windows.FirstOrDefault(w => w.IsKeyWindow && w.RootViewController is not null)
            ?? windows.FirstOrDefault(w => w.RootViewController is not null);
        var top = window?.RootViewController;
        while (top?.PresentedViewController is { } presented && !presented.IsBeingDismissed)
            top = presented;
        return top;
    }

    private static UTType[] ContentTypes(string[] extensions)
    {
        var types = new List<UTType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in extensions)
        {
            var ext = raw.TrimStart('.');
            if (ext.Length == 0) continue;
            if (UTType.CreateFromExtension(ext) is { } type && seen.Add(type.Identifier))
                types.Add(type);
        }
        // Include public.data so custom extensions or files shared with generic MIME types
        // remain selectable, without using public.item which also matches folders.
        if (seen.Add(UTTypes.Data.Identifier))
            types.Add(UTTypes.Data);
        return types.ToArray();
    }

    private static byte[] ReadUrl(NSUrl url, int? maxBytes, string? sizeError, CancellationToken ct)
    {
        var scoped = url.StartAccessingSecurityScopedResource();
        try
        {
            byte[]? result = null;
            Exception? readException = null;
            using var coordinator = new NSFileCoordinator();
            coordinator.CoordinateRead(url, NSFileCoordinatorReadingOptions.WithoutChanges, out var coordError, readUrl =>
            {
                try
                {
                    var path = readUrl.Path ?? url.Path;
                    if (string.IsNullOrEmpty(path))
                        throw new IOException("Selected file path is unavailable.");
                    result = ReadFileLimited(path, maxBytes, sizeError, ct);
                }
                catch (Exception ex) { readException = ex; }
            });
            if (readException is not null) ExceptionDispatchInfo.Capture(readException).Throw();
            if (coordError is not null) throw new NSErrorException(coordError);
            return result ?? throw new IOException("Selected file could not be read.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Record("iOS file picker read failed", ex);
            throw;
        }
        finally
        {
            if (scoped) url.StopAccessingSecurityScopedResource();
            TryDeleteTempCopy(url.Path);
        }
    }

    private static byte[] ReadFileLimited(string path, int? maxBytes, string? sizeError, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (maxBytes is { } limit && stream.CanSeek && stream.Length > limit)
            throw new InvalidOperationException(sizeError ?? Strings.Plugins_PackageTooLarge);

        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (maxBytes is { } max && ms.Length + read > max)
                throw new InvalidOperationException(sizeError ?? Strings.Plugins_PackageTooLarge);
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static void TryDeleteTempCopy(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var tempRoot = Path.GetFullPath(Path.GetTempPath());
            if (!tempRoot.EndsWith(Path.DirectorySeparatorChar))
                tempRoot += Path.DirectorySeparatorChar;
            var fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(tempRoot, StringComparison.Ordinal) && File.Exists(fullPath))
                File.Delete(fullPath);
        }
        catch
        {
            // Best-effort cleanup of the iOS temporary inbox copy.
        }
    }

    private sealed class DocumentDelegate(Action<NSUrl?> onResult) : UIDocumentPickerDelegate
    {
        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls) =>
            onResult(urls.FirstOrDefault());

        public override void WasCancelled(UIDocumentPickerViewController controller) =>
            onResult(null);
    }

    private sealed class PresentationDelegate(Action onDismiss) : UIAdaptivePresentationControllerDelegate
    {
        public override void DidDismiss(UIPresentationController presentationController) =>
            onDismiss();
    }
}
