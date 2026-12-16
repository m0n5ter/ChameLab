using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using ChameLab.Behaviors;
using ChameLab.Localization;
using ChameLab.Services;
using ChameLab.Sync;
using ChameLab.ViewModels;
using ChameLab.Views;

namespace ChameLab;

public partial class App : Application
{
    private const string TrayBalloonShownSetting = "trayBalloonShown";
    private static readonly object ActivationGate = new();
    private static App? _desktopInstance;
    private static bool _activationPending;

    static App()
    {
        // Actipro's TextBox template sets FontStyle=Italic as a local value on PART_Placeholder;
        // override it on template application so watermarks stay upright everywhere.
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<TextBox>(OnTextBoxTemplateApplied);
        ComboBoxPopups.Register();
    }

    private static void OnTextBoxTemplateApplied(TextBox _, TemplateAppliedEventArgs e)
    {
        if ((e.NameScope.Find<Control>("PART_Placeholder")
             ?? e.NameScope.Find<Control>("PART_Watermark")) is { } placeholder)
        {
            placeholder.SetCurrentValue(TextElement.FontStyleProperty, FontStyle.Normal);
        }
    }

    private IClassicDesktopStyleApplicationLifetime? _desktop;
    private MainViewModel? _desktopVm;
    private TrayIcon? _tray;
    private bool _librariesAttempted;
    private SyncService? _sync;
    private bool _syncInForeground = true;

    public override void Initialize()
    {
        Dispatcher.UIThread.UnhandledException += (_, e) => DiagnosticLog.Record("Unhandled UI exception", e.Exception);
        // Migrate saved key search defaults once, before any recovery panel reads them.
        _ = MifareKeySearchSettingsViewModel.Shared;
        // Before any XAML loads, so every view reads its strings in the chosen language.
        LocalizationService.ApplySaved();
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>Quit was chosen from the tray: closing the window really closes the app.</summary>
    public bool IsQuitting { get; private set; }

    /// <summary>
    /// The desktop app stays running with its window closed while it syncs in the background
    /// (Settings → Device sync), so the user's other devices find it.
    /// Debug builds exit immediately when the window closes instead of staying in the tray.
    /// </summary>
#if DEBUG
    public bool KeepsRunning => false;
#else
    public bool KeepsRunning => _desktop is not null && _sync?.IsEnabled == true && SyncService.RunInBackground;
#endif

    public static Task ActivateDesktopAsync()
    {
        App? app;
        lock (ActivationGate)
        {
            app = _desktopInstance;
            if (app is null)
            {
                _activationPending = true;
                return Task.CompletedTask;
            }
        }
        return Dispatcher.UIThread.InvokeAsync(app.ShowWindow).GetTask();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppearanceService.ApplySaved();
        SyncService.Ui = action => Dispatcher.UIThread.Post(action);
        LibrarySync.ConflictSuffix = () => Strings.Sync_ConflictSuffix;
        TrackSyncLifetime();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _desktop = desktop;
            bool pendingActivation;
            lock (ActivationGate)
            {
                _desktopInstance = this;
                pendingActivation = _activationPending;
                _activationPending = false;
            }
            desktop.Exit += (_, _) =>
            {
                IsQuitting = true;
                DiagnosticLog.Record("App exited");
                lock (ActivationGate)
                {
                    if (ReferenceEquals(_desktopInstance, this)) _desktopInstance = null;
                }
            };
            // Started with the system: only the tray icon until the user opens the window.
            var background = !pendingActivation && desktop.Args?.Contains(Autostart.BackgroundArgument) == true;
            if (background) desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            else desktop.MainWindow = CreateMainWindow();
            SyncViewModel.BackgroundChanged += UpdateBackground;
            if (this.TryGetFeature<IActivatableLifetime>() is { } activatable)
                activatable.Activated += (_, e) => { if (e.Kind == ActivationKind.Reopen) Dispatcher.UIThread.Post(ShowWindow); };
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activityLifetime)
        {
            activityLifetime.MainViewFactory = () => CreateMainHost();
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = CreateMainHost();
        }

        base.OnFrameworkInitializationCompleted();
        DiagnosticLog.Record("App initialization completed");
        AppServices.LibraryStore.DiagnosticSink = msg => DiagnosticLog.Record(msg);
        AppServices.SyncReady += sync => Dispatcher.UIThread.Post(() => AttachSync(sync));
        LocalizationService.LanguageChanged += () =>
            _ = AppServices.LibraryStore.SetLocaleAsync(System.Globalization.CultureInfo.CurrentUICulture.Name);
        Dispatcher.UIThread.Post(() => _ = LoadLibrariesAsync(), DispatcherPriority.Background);
    }

    private async Task LoadLibrariesAsync()
    {
        try
        {
            DiagnosticLog.Record("Library loading started");
            var sync = await AppServices.LoadLibrariesAsync();
            if (AppServices.LibraryStore.IsReady)
                DiagnosticLog.Record("Library loading completed");
            else if (AppServices.LibraryStore.ErrorMessage is { } msg)
                DiagnosticLog.Record($"Library loading failed ({AppServices.LibraryStore.ErrorCode}): {msg}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _librariesAttempted = true;
                if (IsQuitting) return;
                if (sync is not null) AttachSync(sync);
                if (_desktop is { MainWindow: null } && !KeepsRunning) ShowWindow();
                UpdateBackground();
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Library loading failed", ex);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _librariesAttempted = true;
                if (IsQuitting) return;
                if (_desktop is { MainWindow: null } && !KeepsRunning) ShowWindow();
                UpdateBackground();
            });
        }
    }

    private void AttachSync(SyncService sync)
    {
        if (IsQuitting || ReferenceEquals(_sync, sync)) return;
        _sync = sync;
        _sync.Changed += UpdateBackground;
        if (_syncInForeground) _sync.Start();
        UpdateBackground();
    }

    private MainWindow CreateMainWindow()
    {
        var window = new MainWindow();
        window.Content = CreateMainHost(window);
        return window;
    }

    private Control CreateMainHost(MainWindow? window = null)
    {
        MainViewModel CreateViewModel() =>
            new(AppServices.Device, AppServices.Cards, AppServices.Dictionaries, AppServices.Firmware);

        try
        {
            var vm = window is null ? CreateViewModel() : _desktopVm ??= CreateViewModel();
            var view = new MainView();
            if (window is not null) window.DataContext = vm;
            view.DataContext = vm;
            return view;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Record("Main view initialization failed", ex);
            var fallback = new ContentControl
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
            ShowStartupError(fallback, ex.Message);
            return fallback;
        }
    }

    private static void ShowStartupError(ContentControl host, string error)
    {
        host.Content = new TextBlock
        {
            Text = $"{Strings.Common_Error}\n{error}",
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
        };
    }

    /// <summary>
    /// Sync edits the libraries on the UI thread and runs while the app runs; phones connect only
    /// while ChameLab is in the foreground (the system would cut the connection anyway).
    /// </summary>
    private void TrackSyncLifetime()
    {
        if ((OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()) && this.TryGetFeature<IActivatableLifetime>() is { } lifetime)
        {
            lifetime.Activated += (_, e) =>
            {
                if (e.Kind != ActivationKind.Background) return;
                DiagnosticLog.Record("App entered foreground");
                _syncInForeground = true;
                _sync?.Start();
            };
            lifetime.Deactivated += (_, e) =>
            {
                if (e.Kind != ActivationKind.Background) return;
                DiagnosticLog.Record("App entered background");
                _syncInForeground = false;
                if (_sync is not null) _ = _sync.StopAsync();
            };
        }
    }

    /// <summary>Shows the tray icon and keeps the app alive with no window while syncing in the background.</summary>
    private void UpdateBackground()
    {
        if (_desktop is null || !_librariesAttempted) return;
        var keep = KeepsRunning;
        _desktop.ShutdownMode = keep ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnMainWindowClose;
        if (keep && _tray is null)
        {
            var open = new NativeMenuItem(Strings.Tray_Open);
            open.Click += (_, _) => ShowWindow();
            var quit = new NativeMenuItem(Strings.Tray_Quit);
            quit.Click += (_, _) => Quit();
            _tray = new TrayIcon
            {
                Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://ChameLab/Assets/chameleon.ico"))),
                ToolTipText = Strings.Tray_Tooltip,
                Menu = new NativeMenu { Items = { open, new NativeMenuItemSeparator(), quit } },
            };
            _tray.Clicked += (_, _) => ShowWindow();
            TrayIcon.SetIcons(this, [_tray]);
        }
        else if (!keep && _tray is not null)
        {
            TrayIcon.SetIcons(this, []);
            _tray.Dispose();
            _tray = null;
            // Nothing keeps a hidden app alive now: show it so it can be closed.
            if (_desktop.MainWindow is not { IsVisible: true }) ShowWindow();
        }
    }

    private void ShowWindow()
    {
        if (_desktop is null) return;
        if (_desktop.MainWindow is null) _desktop.MainWindow = CreateMainWindow();
        var window = _desktop.MainWindow;
        window.Show();
        if (window is MainWindow main) main.RestoreIfMinimized();
        else if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        DesktopHost.BringToFront?.Invoke(window);
    }

    internal void NotifyHiddenToTray()
    {
        if (_desktop is null || !KeepsRunning) return;
        if (_tray is null) UpdateBackground();
        if (_tray is null || DesktopHost.ShowTrayBalloon is not { } show) return;
        if (TryConsumeFirstTrayHide()) show(_tray, Strings.Tray_HiddenTitle, Strings.Tray_HiddenMessage);
    }

    internal static bool TryConsumeFirstTrayHide()
    {
        var shown = false;
        AppSettings.Update(TrayBalloonShownSetting, existing =>
        {
            if (existing is JsonValue value && value.TryGetValue<bool>(out var alreadyShown) && alreadyShown)
                return existing;
            shown = true;
            return JsonValue.Create(true);
        });
        return shown;
    }

    public static void QuitDesktopForUpdate() => _desktopInstance?.Quit();

    private void Quit()
    {
        IsQuitting = true;
        if (_sync is not null) _ = _sync.StopAsync();
        _desktop?.Shutdown();
    }
}
