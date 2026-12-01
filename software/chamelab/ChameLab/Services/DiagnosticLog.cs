using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ChameLab.Services;

/// <summary>Bounded, local diagnostic history shared by the app's platform heads.</summary>
public static class DiagnosticLog
{
    private const string StorageKey = "diagnostics-v1";
    private const int MaxLogLength = 64 * 1024;
    private const int MaxEntryLength = 8 * 1024;
    private static readonly object Gate = new();
    private static IKeyValueStore? _store;
    private static Func<string>? _platformReport;
    private static int? _length;

    public static void Initialize(IKeyValueStore store, Func<string>? platformReport = null)
    {
        lock (Gate)
        {
            if (_store is not null) return;
            _store = store;
            _platformReport = platformReport;
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Record($"Unhandled .NET exception (terminating: {e.IsTerminating})", e.ExceptionObject as Exception);
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
                Record("Unobserved task exception", e.Exception);
            Record($"App started | ChameLab {AppUpdateService.CurrentVersion} | " +
                   $"{RuntimeInformation.OSDescription} | {RuntimeInformation.ProcessArchitecture} | {RuntimeInformation.FrameworkDescription}");
        }
    }

    // Pass fixed event names and app state only. Exception messages and Data can contain user content.
    public static void Record(string activity, Exception? exception = null)
    {
        if (_store is null) return;
        try
        {
            var entry = new StringBuilder(FormattableString.Invariant($"[{DateTimeOffset.UtcNow:O}] {activity}"));
            for (var depth = 0; exception is not null && depth < 5; depth++, exception = exception.InnerException)
            {
                entry.Append("\n  ").Append(exception.GetType().FullName).Append(" [0x")
                    .Append(exception.HResult.ToString("X8")).Append(']');
                var stack = new StackTrace(exception, fNeedFileInfo: false).ToString();
                entry.Append('\n').Append(stack);
                if (entry.Length >= MaxEntryLength) break;
            }
            if (entry.Length > MaxEntryLength) entry.Length = MaxEntryLength;
            entry.Append('\n');
            var text = entry.ToString();

            lock (Gate)
            {
                if (_store is IAppendableStore appendable && _length is { } length && length + text.Length <= MaxLogLength)
                {
                    appendable.Append(StorageKey, text);
                    _length = length + text.Length;
                }
                else
                {
                    var log = _store.Read(StorageKey) + text;
                    if (log.Length > MaxLogLength)
                    {
                        // Keep complete entries. Every header starts at the left margin.
                        var boundary = log.IndexOf("\n[", log.Length - MaxLogLength / 2, StringComparison.Ordinal);
                        log = log[(boundary + 1)..];
                    }
                    _store.Write(StorageKey, log);
                    _length = log.Length;
                }
            }
        }
        catch (Exception)
        {
            // Diagnostics are best effort even during a fatal exception or when storage is full.
            lock (Gate) _length = null;
        }
    }

    public static byte[] Export()
    {
        string? log;
        lock (Gate) log = _store?.Read(StorageKey);

        var report = new StringBuilder("ChameLab diagnostics\n");
        report.AppendLine(FormattableString.Invariant($"Exported at {DateTimeOffset.UtcNow:O}"));
        report.AppendLine();
        report.AppendLine("Application log (oldest first)");
        report.AppendLine(log ?? "No application log entries are available.");
        if (_platformReport is { } getPlatformReport)
        {
            report.AppendLine();
            try
            {
                report.AppendLine(getPlatformReport());
            }
            catch (Exception ex)
            {
                report.AppendLine($"Platform diagnostics unavailable ({ex.GetType().Name}).");
            }
        }
        return Encoding.UTF8.GetBytes(report.ToString());
    }
}
