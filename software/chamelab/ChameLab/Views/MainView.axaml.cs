using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ChameLab.Behaviors;
using ChameLab.Controls;
using ChameLab.Services;
using ChameLab.ViewModels;

namespace ChameLab.Views;

public partial class MainView : UserControl
{
    /// <summary>Below this the layout switches to phone mode (tighter margins, labels hidden).</summary>
    private const double CompactWidth = 760;
    /// <summary>Width of the docked nav pane (OpenPaneLength).</summary>
    private const double PaneWidth = 260;
    private (bool Compact, bool Overlay)? _was;
    private MainViewModel? _vm;
    private bool _quitting;
    private TopLevel? _topLevel;
    private IInputPane? _inputPane;
    private IInsetsManager? _insets;
    /// <summary>Size of the top level while the keyboard is closed.</summary>
    private Size _restSize;
    private Rect _lastBounds;

    public MainView()
    {
        InitializeComponent();
        SlotPickerDialog.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && SlotPickerDialog.IsVisible)
                SlotCardPicker.FocusFilter();
        };
        Mfkey32Dialog.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && Mfkey32Dialog.IsVisible)
                Dispatcher.UIThread.Post(() =>
                {
                    if (Mfkey32Dialog.IsVisible) Mfkey32DialogCard.Focus();
                }, DispatcherPriority.Background);
        };
        // React to size so the nav pane overlays on phones and docks on desktop.
        this.GetObservable(BoundsProperty).Subscribe(new AnonymousObserver(OnBoundsChanged));
        // Let view models reach the file dialogs through the hosting window.
        StorageService.TopLevelAccessor = () => TopLevel.GetTopLevel(this);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            if (OperatingSystem.IsAndroid()) _vm.SetViewAttached(false);
        }
        _vm = DataContext as MainViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            if (OperatingSystem.IsAndroid()) _vm.SetViewAttached(_topLevel is not null);
        }
        _was = null;
        Adapt(Bounds);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is null) return;
        if (OperatingSystem.IsAndroid()) _vm?.SetViewAttached(true);
        _topLevel.BackRequested += OnBackRequested;
        SystemBack.Handler = HandleBack;
        _inputPane = _topLevel.InputPane;
        if (_inputPane is not null) _inputPane.StateChanged += OnInputPaneChanged;
        _insets = _topLevel.InsetsManager;
        if (_insets is not null) _insets.SafeAreaChanged += OnSafeAreaChanged;
        LocalizationService.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (OperatingSystem.IsAndroid()) _vm?.SetViewAttached(false);
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        if (_topLevel is not null) _topLevel.BackRequested -= OnBackRequested;
        if (SystemBack.Handler?.Target == this) SystemBack.Handler = null;
        if (_inputPane is not null) _inputPane.StateChanged -= OnInputPaneChanged;
        if (_insets is not null) _insets.SafeAreaChanged -= OnSafeAreaChanged;
        _topLevel = null;
        _inputPane = null;
        _insets = null;
    }

    /// <summary>
    /// Views read their strings once, when they are built, so a new UI language takes effect by
    /// building the whole view again over the same view models: the page, the connection,
    /// running operations and unsaved edits all carry on. Posted, so the language picker that
    /// raised the change finishes its own selection first.
    /// </summary>
    private void OnLanguageChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (Parent is not ContentControl host || !ReferenceEquals(host.Content, this)) return;
            LocalizationService.UseOnThisThread();
            var vm = DataContext;
            // Lets the old views drop their bindings and handlers on the view models.
            DataContext = null;
            // Attached before it gets the view models, so its pages already see the window
            // (file dialogs) when they first bind.
            var view = new MainView();
            host.Content = view;
            view.DataContext = vm;
        });
    }

    /// <summary>
    /// System Back (Android button or gesture, browser history, mouse back button) undoes the
    /// innermost thing first: an open drop-down, a dialog, an editor, the overlaid navigation,
    /// then the page. Only on the start page does it reach the platform, and there only on the
    /// second press, so a single stray Back doesn't close the app.
    /// </summary>
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!e.Handled) e.Handled = HandleBack();
    }

    /// <summary>The Back of <see cref="OnBackRequested"/>; true when the app took it.</summary>
    private bool HandleBack()
    {
        if (_quitting) return true;
        if (_topLevel is null || DataContext is not MainViewModel vm) return false;
        return CloseTopPopup(_topLevel)
               || DialogKeys.TryCancel(_topLevel)
               // Nothing to cancel while firmware installs, and Back must not leave the dialog either.
               || vm.Firmware.IsDialogOpen
               || DialogKeys.TryGoBack(_topLevel)
               || vm.TryGoBack()
               // Only phones and the browser tab close on an unhandled Back; desktop ignores it.
               || (OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser()) && (!vm.ConfirmExit() || Quit(vm));
    }

    /// <summary>
    /// Leaving the app lets the device go and, where the platform would only hide the app,
    /// closes it. Returns true while the app handles the exit, so Back goes no further.
    /// </summary>
    private bool Quit(MainViewModel vm)
    {
        if (PlatformExit.Quit is not { } quit) return false;
        _quitting = true;
        _ = QuitAsync(vm, quit);
        return true;
    }

    private static async Task QuitAsync(MainViewModel vm, Action quit)
    {
        await vm.ReleaseDeviceAsync();
        if (PlatformExit.Quit == quit) quit();
    }

    // ---- Folder names, edited in place ----------------------------------

    private void OnFolderNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control { DataContext: FolderViewModel folder }) return;
        if (e.Key == Key.Enter) folder.Owner.CommitRename(folder);
        else if (e.Key == Key.Escape) FolderBrowser.CancelRename(folder);
        else return;
        e.Handled = true;
    }

    private void OnFolderNameLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: FolderViewModel folder }) folder.Owner.CommitRename(folder);
    }

    /// <summary>Closes the most recently opened flyout or drop-down, if any.</summary>
    private static bool CloseTopPopup(TopLevel top)
    {
        var popups = top.OpenedPopups;
        for (var i = popups.Count - 1; i >= 0; i--)
        {
            var popup = popups[i];
            if (!popup.IsOpen || !popup.IsLightDismissEnabled) continue;
            popup.Close();
            return true;
        }
        return false;
    }

    private void OnInputPaneChanged(object? sender, InputPaneStateEventArgs e)
    {
        if (KeepClearOfKeyboard(e.NewState == InputPaneState.Open ? e.EndRect : default)) RevealFocused();
    }

    /// <summary>
    /// Android reports the keyboard only through its slide animation. When the app goes to the
    /// background the keyboard is dropped without one, so no state change arrives and the room
    /// kept for it would stay empty on return. Every insets change raises this, though, so the
    /// keyboard is re-checked here. Posted: Android raises it before it updates the pane state.
    /// </summary>
    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_inputPane is not null)
                KeepClearOfKeyboard(_inputPane.State == InputPaneState.Open ? _inputPane.OccludedRect : default);
        });
    }

    /// <summary>The focused field may now sit under the keyboard; scrolls it back up once laid out.</summary>
    private void RevealFocused()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_topLevel?.FocusManager?.GetFocusedElement() is Control focused) focused.BringIntoView();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// When the keyboard overlays the app, the shell gives up the part it covers.
    /// If the platform also resizes the view, that space is already clear.
    /// Returns true when the shell reserves extra space for the keyboard.
    /// </summary>
    private bool KeepClearOfKeyboard(Rect keyboard)
    {
        var root = this.FindControl<Grid>("Root");
        if (_topLevel is null || root is null) return false;

        var covered = 0d;
        if (keyboard.Height <= 0)
        {
            _restSize = _topLevel.ClientSize;
        }
        else if (this.TransformToVisual(_topLevel) is { } toTop)
        {
            // Padding here is the system bars' safe area, already kept clear by the top level.
            var mine = new Rect(Bounds.Size).Deflate(Padding).TransformToAABB(toTop);
            var size = _topLevel.ClientSize;
            // A change of width is a rotation, not the platform making room for the keyboard.
            var shrunk = size.Width == _restSize.Width ? Math.Max(0, _restSize.Height - size.Height) : 0;
            covered = Math.Max(0, keyboard.Intersect(mine).Height - shrunk);
        }
        if (root.Margin.Bottom != covered) root.Margin = new Thickness(0, 0, 0, covered);
        Classes.Set("keyboard", covered > 0);
        return covered > 0;
    }

    /// <summary>Re-checks the keyboard overlap after a resize (rotation, or the platform's own resize).</summary>
    private void OnBoundsChanged(Rect bounds)
    {
        var shrank = bounds.Width == _lastBounds.Width && bounds.Height < _lastBounds.Height;
        _lastBounds = bounds;
        Adapt(bounds);
        if (_inputPane is not null)
            KeepClearOfKeyboard(_inputPane.State == InputPaneState.Open ? _inputPane.OccludedRect : default);
        // Likely made shorter for the keyboard by the platform itself.
        if (shrank && _topLevel?.FocusManager?.GetFocusedElement() is TextBox or HexEditor) RevealFocused();
    }

    /// <summary>
    /// Picks the layout from the width offered, before the shell is measured. On the first pass
    /// the shell has no template yet, so a narrow start comes up with the pane already closed;
    /// adapting only from the bounds, after layout, would show the open pane sliding shut.
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width)) Adapt(new Rect(availableSize));
        return base.MeasureOverride(availableSize);
    }

    // Pages differ in how much room they need, so the pane may dock or overlay on navigation.
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentPage)) Adapt(Bounds);
    }

    private void Adapt(Rect bounds)
    {
        if (DataContext is not MainViewModel vm || bounds.Width <= 0) return;
        var shell = this.FindControl<SplitView>("Shell");
        if (shell is null) return;

        var compact = bounds.Width < CompactWidth;
        // The pane overlays the content once docking it would squeeze the current page.
        var overlay = compact || bounds.Width < PaneWidth + vm.CurrentPage.MinContentWidth;
        if ((compact, overlay) == _was) return;  // only react when crossing a threshold
        var overlayChanged = overlay != _was?.Overlay;
        _was = (compact, overlay);

        Classes.Set("compact", compact);
        // Its opposite, for styles that must not depend on their order against the compact ones
        // (container queries).
        Classes.Set("wide", !compact);
        if (!overlayChanged) return;

        vm.IsCompact = overlay;
        shell.DisplayMode = overlay ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;

        // Docked: keep the pane open; overlaying: start collapsed.
        vm.IsPaneOpen = !overlay;
    }

    private sealed class AnonymousObserver(Action<Rect> onNext) : IObserver<Rect>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(Rect value) => onNext(value);
    }
}
