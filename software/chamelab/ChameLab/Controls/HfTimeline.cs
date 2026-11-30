using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using ChameLab.Models;

namespace ChameLab.Controls;

/// <summary>Reader and card events on a shared time axis, with a cursor tied to the selected frame.</summary>
public sealed class HfTimeline : Control
{
    private const double HorizontalPadding = 10;
    private const double IconSize = 14;
    private const double IconGap = 6;
    private const double CursorOverhang = 11;

    public static readonly StyledProperty<Geometry?> ReaderIconProperty =
        AvaloniaProperty.Register<HfTimeline, Geometry?>(nameof(ReaderIcon));
    public static readonly StyledProperty<Geometry?> CardIconProperty =
        AvaloniaProperty.Register<HfTimeline, Geometry?>(nameof(CardIcon));

    public static readonly StyledProperty<IReadOnlyList<HfAnnotatedFrame>?> FramesProperty =
        AvaloniaProperty.Register<HfTimeline, IReadOnlyList<HfAnnotatedFrame>?>(nameof(Frames));

    public static readonly StyledProperty<HfAnnotatedFrame?> SelectedFrameProperty =
        AvaloniaProperty.Register<HfTimeline, HfAnnotatedFrame?>(nameof(SelectedFrame), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IBrush?> ReaderBrushProperty =
        AvaloniaProperty.Register<HfTimeline, IBrush?>(nameof(ReaderBrush), Brushes.SteelBlue);
    public static readonly StyledProperty<IBrush?> CardBrushProperty =
        AvaloniaProperty.Register<HfTimeline, IBrush?>(nameof(CardBrush), Brushes.SeaGreen);
    public static readonly StyledProperty<IBrush?> CursorBrushProperty =
        AvaloniaProperty.Register<HfTimeline, IBrush?>(nameof(CursorBrush), Brushes.Orange);
    public static readonly StyledProperty<IBrush?> CursorOutlineBrushProperty =
        AvaloniaProperty.Register<HfTimeline, IBrush?>(nameof(CursorOutlineBrush), Brushes.White);
    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<HfTimeline, IBrush?>(nameof(TrackBrush), Brushes.Gray);
    public static readonly StyledProperty<IBrush?> TextBrushProperty =
        AvaloniaProperty.Register<HfTimeline, IBrush?>(nameof(TextBrush), Brushes.Gray);

    private bool _dragging;

    static HfTimeline()
    {
        AffectsRender<HfTimeline>(FramesProperty, SelectedFrameProperty, ReaderBrushProperty, CardBrushProperty,
            CursorBrushProperty, CursorOutlineBrushProperty, TrackBrushProperty, TextBrushProperty,
            ReaderIconProperty, CardIconProperty);
        ClipToBoundsProperty.OverrideDefaultValue<HfTimeline>(true);
    }

    public HfTimeline() => Focusable = true;

    public IReadOnlyList<HfAnnotatedFrame>? Frames { get => GetValue(FramesProperty); set => SetValue(FramesProperty, value); }
    public HfAnnotatedFrame? SelectedFrame { get => GetValue(SelectedFrameProperty); set => SetValue(SelectedFrameProperty, value); }
    public IBrush? ReaderBrush { get => GetValue(ReaderBrushProperty); set => SetValue(ReaderBrushProperty, value); }
    public IBrush? CardBrush { get => GetValue(CardBrushProperty); set => SetValue(CardBrushProperty, value); }
    public IBrush? CursorBrush { get => GetValue(CursorBrushProperty); set => SetValue(CursorBrushProperty, value); }
    public IBrush? CursorOutlineBrush { get => GetValue(CursorOutlineBrushProperty); set => SetValue(CursorOutlineBrushProperty, value); }
    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public IBrush? TextBrush { get => GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    /// <summary>Drawn before the reader track, in <see cref="ReaderBrush"/>; a 24×24 path like the app's icons.</summary>
    public Geometry? ReaderIcon { get => GetValue(ReaderIconProperty); set => SetValue(ReaderIconProperty, value); }
    /// <summary>Drawn before the card track, in <see cref="CardBrush"/>.</summary>
    public Geometry? CardIcon { get => GetValue(CardIconProperty); set => SetValue(CardIconProperty, value); }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Frames is not { Count: > 0 } frames || Bounds.Width <= HorizontalPadding * 2 || Bounds.Height < 50) return;

        var positions = Positions(frames, out var span);
        var width = Bounds.Width;
        var left = LeftEdge;
        var usable = Math.Max(1, width - left - HorizontalPadding);
        var readerY = 14.0;
        var cardY = 30.0;
        var trackPen = new Pen(TrackBrush, 1);
        DrawTrackIcon(context, ReaderIcon, ReaderBrush, readerY);
        DrawTrackIcon(context, CardIcon, CardBrush, cardY);
        context.DrawLine(trackPen, new Point(left, readerY), new Point(width - HorizontalPadding, readerY));
        context.DrawLine(trackPen, new Point(left, cardY), new Point(width - HorizontalPadding, cardY));

        for (var i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            var x = positions[i];
            var eventWidth = frame.Frame.Duration is { } duration && frame.HasTiming
                ? Math.Max(3, duration / span * usable)
                : 3;
            eventWidth = Math.Min(eventWidth, width - HorizontalPadding - x);
            var y = frame.Frame.IsReader ? readerY : cardY;
            context.DrawRectangle(frame.Frame.IsReader ? ReaderBrush : CardBrush, null,
                new Rect(x, y - 5, Math.Max(1, eventWidth), 10), 2, 2);
        }

        DrawAxisLabels(context, frames, width);

        if (SelectedFrame is { } selected)
        {
            var index = IndexOf(frames, selected);
            if (index < 0 || CursorBrush is not { } cursor) return;
            var x = positions[index];
            var pen = new Pen(cursor, 1.5);
            // Reaching as far above the reader track as below the card track.
            context.DrawLine(pen, new Point(x, readerY - CursorOverhang), new Point(x, cardY + CursorOverhang));
            // One marker, on the selected event's own track, ringed so it stands out from the event bars under it.
            var selectedY = selected.Frame.IsReader ? readerY : cardY;
            var outline = CursorOutlineBrush is { } ring ? new Pen(ring, 2) : null;
            context.DrawEllipse(cursor, outline, new Point(x, selectedY), 5, 5);
        }
    }

    /// <summary>Where the tracks start: after the direction icons, when there are any.</summary>
    private double LeftEdge => HorizontalPadding + (ReaderIcon is not null || CardIcon is not null ? IconSize + IconGap : 0);

    /// <summary>A 24×24 icon geometry, scaled down and centered on the track it names.</summary>
    private static void DrawTrackIcon(DrawingContext context, Geometry? icon, IBrush? brush, double y)
    {
        if (icon is null || brush is null) return;
        var scale = IconSize / 24;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) *
                                     Matrix.CreateTranslation(HorizontalPadding, y - IconSize / 2)))
            context.DrawGeometry(brush, null, icon);
    }

    private void DrawAxisLabels(DrawingContext context, IReadOnlyList<HfAnnotatedFrame> frames, double width)
    {
        if (TextBrush is not { } brush || !frames[0].HasTiming) return;
        var first = Label(frames[0].TimeText, brush);
        var last = Label(frames[^1].TimeText, brush);
        var y = Bounds.Height - 14;
        var left = LeftEdge;
        if (first.Width + last.Width + 24 > width - left - HorizontalPadding) return;
        context.DrawText(first, new Point(left, y));
        context.DrawText(last, new Point(width - HorizontalPadding - last.Width, y));
    }

    private static FormattedText Label(string text, IBrush brush) => new(text, CultureInfo.CurrentUICulture,
        FlowDirection.LeftToRight, new Typeface("monospace"), 10, brush);

    private double[] Positions(IReadOnlyList<HfAnnotatedFrame> frames, out double span)
    {
        var timed = frames.All(f => f.HasTiming);
        double[] offsets;
        if (timed)
        {
            var origin = frames[0].Frame.Timestamp!.Value;
            offsets = frames.Select(f => (double)(uint)(f.Frame.Timestamp!.Value - origin)).ToArray();
            span = frames.Select((f, i) => offsets[i] + (f.Frame.Duration ?? 0)).Max();
        }
        else
        {
            offsets = frames.Select((_, i) => (double)i).ToArray();
            span = frames.Count - 1;
        }
        span = Math.Max(1, span);
        var left = LeftEdge;
        var usable = Math.Max(1, Bounds.Width - left - HorizontalPadding);
        var scale = span;
        return offsets.Select(offset => left + offset / scale * usable).ToArray();
    }

    private static int IndexOf(IReadOnlyList<HfAnnotatedFrame> frames, HfAnnotatedFrame selected)
    {
        for (var i = 0; i < frames.Count; i++)
            if (ReferenceEquals(frames[i], selected) || frames[i].Index == selected.Index) return i;
        return -1;
    }

    private void SelectNearest(double x)
    {
        if (Frames is not { Count: > 0 } frames || Bounds.Width <= HorizontalPadding * 2) return;
        var positions = Positions(frames, out _);
        var nearest = 0;
        var distance = double.MaxValue;
        for (var i = 0; i < positions.Length; i++)
        {
            var next = Math.Abs(positions[i] - x);
            if (next >= distance) continue;
            nearest = i;
            distance = next;
        }
        SelectedFrame = frames[nearest];
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (e.Pointer.Type == PointerType.Mouse && !point.Properties.IsLeftButtonPressed) return;
        _dragging = true;
        e.Pointer.Capture(this);
        SelectNearest(point.Position.X);
        Focus();
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        SelectNearest(e.GetPosition(this).X);
        e.PreventGestureRecognition();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        SelectNearest(e.GetPosition(this).X);
        _dragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Frames is not { Count: > 0 } frames || e.Key is not (Key.Left or Key.Right)) return;
        var current = SelectedFrame is { } selected ? IndexOf(frames, selected) : 0;
        var next = Math.Clamp(current + (e.Key == Key.Left ? -1 : 1), 0, frames.Count - 1);
        SelectedFrame = frames[next];
        e.Handled = true;
    }
}
