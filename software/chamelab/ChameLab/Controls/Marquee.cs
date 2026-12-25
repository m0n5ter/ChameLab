using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace ChameLab.Controls;

/// <summary>
/// Shows its child on one line; when the child is wider than the space, slides it to the end and back,
/// pausing at each end. A child that fits stays still.
/// </summary>
/// <remarks>
/// Frames are requested only while the child slides: the pauses wait on a timer, and a marquee
/// scrolled out of view finishes its slide and waits at that end until it comes back. Every frame
/// redraws the whole window, so a marquee asking for frames while still kept the app rendering at
/// the display's rate (120 Hz on some phones) for nothing.
/// </remarks>
public class Marquee : Decorator
{
    public double Speed { get; set; } = 30; // px per second
    public TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(1.5);

    private readonly TranslateTransform _shift = new();
    private double _overflow;
    private double _childWidth;
    private bool _running;
    private bool _forward;
    private bool _inView = true;
    private bool _waitingForView;
    private bool _waitingForVisible;
    private TimeSpan? _slideStart;
    private IDisposable? _pauseTimer;

    public Marquee()
    {
        ClipToBounds = true;
        EffectiveViewportChanged += (_, e) =>
        {
            if (!IsEffectivelyVisible)
            {
                Stop(watchVisibility: _overflow > 0.5);
                return;
            }
            _inView = e.EffectiveViewport.Width > 0 && e.EffectiveViewport.Height > 0;
            if (_inView && _overflow > 0.5)
            {
                if (!_running) Start();
                else if (_waitingForView) BeginSlide();
            }
        };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;
        child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        return new Size(Math.Min(child.DesiredSize.Width, availableSize.Width), child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;
        if (!Equals(child.RenderTransform, _shift)) child.RenderTransform = _shift;
        child.Arrange(new Rect(0, 0, Math.Max(finalSize.Width, child.DesiredSize.Width), finalSize.Height));
        var childWidth = child.DesiredSize.Width;
        if (Math.Abs(childWidth - _childWidth) > 0.5)
        {
            _childWidth = childWidth;
            Stop(watchVisibility: false);
        }
        _overflow = childWidth - finalSize.Width;
        if (_overflow > 0.5)
        {
            // Resting past a new, shorter end would cut the text off.
            if (-_shift.X > _overflow) _shift.X = -_overflow;
            if (IsEffectivelyVisible) Start();
            else Stop(watchVisibility: true);
        }
        else Stop(watchVisibility: false);
        return finalSize;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_overflow > 0.5 && !_running)
        {
            if (IsEffectivelyVisible) Start();
            else WatchVisibility(true);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Stop(watchVisibility: false);
    }

    private void WatchVisibility(bool enable)
    {
        if (_waitingForVisible == enable) return;
        _waitingForVisible = enable;
        if (enable) LayoutUpdated += OnLayoutUpdated;
        else LayoutUpdated -= OnLayoutUpdated;
    }

    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible) return;
        WatchVisibility(false);
        if (_overflow > 0.5 && !_running)
        {
            _inView = true;
            Start();
        }
    }

    private void Start()
    {
        WatchVisibility(false);
        if (_running) return;
        _running = true;
        _forward = true;
        _shift.X = 0;
        Rest();
    }

    private void Stop(bool watchVisibility)
    {
        _running = false;
        _waitingForView = false;
        _inView = true;
        _slideStart = null;
        _pauseTimer?.Dispose();
        _pauseTimer = null;
        _shift.X = 0;
        WatchVisibility(watchVisibility);
    }

    /// <summary>Holds still at an end, without asking for frames, then slides on.</summary>
    private void Rest()
    {
        _pauseTimer?.Dispose();
        _pauseTimer = DispatcherTimer.RunOnce(BeginSlide, Pause);
    }

    private void BeginSlide()
    {
        _pauseTimer = null;
        _waitingForView = false;
        if (!_running) return;
        // Hidden: wait for the next layout pass where it becomes visible again.
        if (!IsEffectivelyVisible) { Stop(watchVisibility: _overflow > 0.5); return; }
        if (!_inView) { _waitingForView = true; return; }
        _slideStart = null;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Tick);
    }

    private void Tick(TimeSpan now)
    {
        if (!_running) return;
        if (!IsEffectivelyVisible) { Stop(watchVisibility: _overflow > 0.5); return; }
        _slideStart ??= now;
        var travelled = (now - _slideStart.Value).TotalSeconds * Speed;
        if (travelled >= _overflow)
        {
            _shift.X = _forward ? -_overflow : 0;
            _forward = !_forward;
            Rest();
            return;
        }
        _shift.X = _forward ? -travelled : travelled - _overflow;
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(Tick);
    }
}
