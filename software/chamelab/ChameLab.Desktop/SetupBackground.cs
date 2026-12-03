using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace ChameLab.Desktop;

/// <summary>Soft moving lights shared by every page of the setup window.</summary>
internal sealed class SetupBackground : Control
{
    private readonly Stopwatch _clock = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly IBrush _teal = Glow(Color.Parse("#42CDB4"));
    private readonly IBrush _violet = Glow(Color.Parse("#9B83F2"));
    private readonly IBrush _gold = Glow(Color.Parse("#DBB66C"));

    internal SetupBackground()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _timer.Tick += (_, _) => InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _clock.Start();
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        _clock.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        var scale = Math.Max(width, height);
        var time = _clock.Elapsed.TotalSeconds;
        // Independent breathing cycles vary each circle's radius by 24% without changing its shape.
        var tealRadius = scale * 0.46 * (1 + 0.24 * Math.Sin(time / 12 * Math.Tau));
        var violetRadius = scale * 0.43 * (1 + 0.24 * Math.Sin(time / 15 * Math.Tau + 2.1));
        var goldRadius = scale * 0.48 * (1 + 0.24 * Math.Sin(time / 18 * Math.Tau + 4.2));
        // Different periods and harmonics form smooth, closed curved paths without abrupt turns.
        DrawGlow(context, _teal, width, height, tealRadius, time / 32 * Math.Tau, 0.20, 0.30, 0.26, 0.30);
        DrawGlow(context, _violet, width, height, violetRadius, time / 41 * Math.Tau + 2.1, 0.78, 0.34, 0.25, 0.33);
        DrawGlow(context, _gold, width, height, goldRadius, time / 37 * Math.Tau + 4.2, 0.48, 0.82, 0.30, 0.24);
    }

    private static void DrawGlow(DrawingContext context, IBrush brush, double width, double height,
        double radius, double phase, double centerX, double centerY, double travelX, double travelY)
    {
        var x = centerX + travelX * (0.78 * Math.Sin(phase) + 0.22 * Math.Sin(2 * phase + 0.6));
        var y = centerY + travelY * (0.76 * Math.Cos(phase) + 0.24 * Math.Sin(2 * phase));
        context.DrawEllipse(brush, null, new Point(width * x, height * y), radius, radius);
    }

    private static IBrush Glow(Color color) => new RadialGradientBrush
    {
        Center = RelativePoint.Center,
        GradientOrigin = RelativePoint.Center,
        GradientStops = new GradientStops
        {
            new(Color.FromArgb(52, color.R, color.G, color.B), 0),
            new(Color.FromArgb(32, color.R, color.G, color.B), 0.38),
            new(Color.FromArgb(10, color.R, color.G, color.B), 0.72),
            new(Color.FromArgb(0, color.R, color.G, color.B), 1),
        },
    }.ToImmutable();
}
