using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Threading;
using ChameLab.Services;
using ReactiveUI;

namespace ChameLab.ViewModels;

public abstract class ViewModelBase : ReactiveObject
{
    /// <summary>
    /// True only in headless unit tests (no Avalonia application shell and not Browser WASM).
    /// GUI runs (Desktop, Android, iOS, Browser) always execute async SQLite operations without blocking.
    /// </summary>
    internal static bool IsHeadlessTest =>
        Application.Current is null && !PlatformLimits.UiThreadMustNotBlock;

    internal static void RunAsyncOrSyncInTests(Func<Task> work)
    {
        if (!IsHeadlessTest)
        {
            _ = work();
            return;
        }
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { work().GetAwaiter().GetResult(); }
        finally { SynchronizationContext.SetSynchronizationContext(prev); }
    }

    internal static ICommand AsyncCommand(Func<Task> execute, IObservable<bool>? canExecute = null) =>
        IsHeadlessTest
            ? ReactiveCommand.Create(() => RunAsyncOrSyncInTests(execute), canExecute)
            : ReactiveCommand.CreateFromTask(execute, canExecute);

    internal static ICommand AsyncCommand<TParam>(Func<TParam, Task> execute, IObservable<bool>? canExecute = null) =>
        IsHeadlessTest
            ? ReactiveCommand.Create<TParam>(p => RunAsyncOrSyncInTests(() => execute(p)), canExecute)
            : ReactiveCommand.CreateFromTask(execute, canExecute);

    internal static void DispatchOrRun(Action action)
    {
        if (Application.Current is not null)
            Dispatcher.UIThread.Post(action);
        else
            action();
    }

    internal static async Task InvokeOnUiAsync(Action action)
    {
        if (Application.Current is not null)
            await Dispatcher.UIThread.InvokeAsync(action);
        else
            action();
    }

    internal sealed class PostedProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => DispatchOrRun(() => report(value));
    }
}
