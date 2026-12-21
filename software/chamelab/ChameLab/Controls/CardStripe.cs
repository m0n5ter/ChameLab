using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;

namespace ChameLab.Controls;

/// <summary>Side of a card row that a <see cref="CardStripe"/> hugs.</summary>
public enum CardStripeEdge
{
    Left,
    Right,
}

/// <summary>
/// Full-height colored accent stripe inside a rounded <c>Border.cardclip</c>, with concave inner
/// fillets that curve smoothly into the top and bottom borders of the card. Supports single-color
/// stripes (cards, dictionaries, active-card indicator) and vertically split two-color stripes
/// (HF / LF slot tiles).
/// </summary>
public sealed class CardStripe : Control, ICustomHitTest
{
    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<CardStripe, IBrush?>(nameof(Brush));

    public static readonly StyledProperty<IBrush?> TopBrushProperty =
        AvaloniaProperty.Register<CardStripe, IBrush?>(nameof(TopBrush));

    public static readonly StyledProperty<IBrush?> BottomBrushProperty =
        AvaloniaProperty.Register<CardStripe, IBrush?>(nameof(BottomBrush));

    public static readonly StyledProperty<IBrush?> EmptyBrushProperty =
        AvaloniaProperty.Register<CardStripe, IBrush?>(nameof(EmptyBrush));

    public static readonly StyledProperty<double> StripeWidthProperty =
        AvaloniaProperty.Register<CardStripe, double>(nameof(StripeWidth), 8);

    public static readonly StyledProperty<double> FilletRadiusProperty =
        AvaloniaProperty.Register<CardStripe, double>(nameof(FilletRadius), 8);

    public static readonly StyledProperty<CardStripeEdge> EdgeProperty =
        AvaloniaProperty.Register<CardStripe, CardStripeEdge>(nameof(Edge), CardStripeEdge.Left);

    public static readonly StyledProperty<bool> RoundTopProperty =
        AvaloniaProperty.Register<CardStripe, bool>(nameof(RoundTop), true);

    public static readonly StyledProperty<bool> RoundBottomProperty =
        AvaloniaProperty.Register<CardStripe, bool>(nameof(RoundBottom), true);

    static CardStripe()
    {
        AffectsMeasure<CardStripe>(StripeWidthProperty, FilletRadiusProperty, EdgeProperty, RoundTopProperty, RoundBottomProperty);
        AffectsRender<CardStripe>(BrushProperty, TopBrushProperty, BottomBrushProperty, EmptyBrushProperty,
            StripeWidthProperty, FilletRadiusProperty, EdgeProperty, RoundTopProperty, RoundBottomProperty);
    }

    private readonly record struct GeometryKey(
        double Width, double Height, double StripeWidth, double Radius,
        CardStripeEdge Edge, bool RoundTop, bool RoundBottom, bool Split);

    private GeometryKey _cachedKey;
    private StreamGeometry? _topGeometry;
    private StreamGeometry? _bottomGeometry;

    public CardStripe() => SyncMargin();

    public IBrush? Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public IBrush? TopBrush { get => GetValue(TopBrushProperty); set => SetValue(TopBrushProperty, value); }
    public IBrush? BottomBrush { get => GetValue(BottomBrushProperty); set => SetValue(BottomBrushProperty, value); }
    public IBrush? EmptyBrush { get => GetValue(EmptyBrushProperty); set => SetValue(EmptyBrushProperty, value); }
    public double StripeWidth { get => GetValue(StripeWidthProperty); set => SetValue(StripeWidthProperty, value); }
    public double FilletRadius { get => GetValue(FilletRadiusProperty); set => SetValue(FilletRadiusProperty, value); }
    public CardStripeEdge Edge { get => GetValue(EdgeProperty); set => SetValue(EdgeProperty, value); }
    public bool RoundTop { get => GetValue(RoundTopProperty); set => SetValue(RoundTopProperty, value); }
    public bool RoundBottom { get => GetValue(RoundBottomProperty); set => SetValue(RoundBottomProperty, value); }

    private double InnerExtension => (RoundTop || RoundBottom) ? Math.Max(0, FilletRadius) : 0;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilletRadiusProperty ||
            change.Property == EdgeProperty ||
            change.Property == RoundTopProperty ||
            change.Property == RoundBottomProperty)
        {
            SyncMargin();
        }
    }

    // Extend Bounds inward by the fillet radius using a matching negative margin so layout width
    // stays equal to StripeWidth while every painted fillet pixel remains strictly inside Bounds.
    private void SyncMargin()
    {
        var ext = InnerExtension;
        var margin = Edge == CardStripeEdge.Right
            ? new Thickness(-ext, 0, 0, 0)
            : new Thickness(0, 0, -ext, 0);
        if (Margin != margin)
            SetCurrentValue(MarginProperty, margin);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(Math.Max(0, StripeWidth) + InnerExtension, 0);

    public bool HitTest(Point point)
    {
        if (point.Y < 0 || point.Y > Bounds.Height) return false;
        var sw = Math.Clamp(StripeWidth, 0, Bounds.Width);
        return Edge == CardStripeEdge.Right
            ? point.X >= Bounds.Width - sw && point.X <= Bounds.Width
            : point.X >= 0 && point.X <= sw;
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;

        var top = TopBrush ?? Brush ?? EmptyBrush;
        var bottom = BottomBrush ?? Brush ?? EmptyBrush;
        if (top is null && bottom is null) return;

        var sw = Math.Clamp(StripeWidth, 0, width);
        if (sw <= 0) return;

        var split = !SameBrush(top, bottom);
        var maxR = Math.Min(Math.Max(0, width - sw), height / 2);
        var r = Math.Clamp(FilletRadius, 0, maxR);

        EnsureGeometries(new GeometryKey(width, height, sw, r, Edge, RoundTop, RoundBottom, split));

        if (!split)
        {
            if (top is not null && _topGeometry is not null)
                context.DrawGeometry(top, null, _topGeometry);
            return;
        }

        if (top is not null && _topGeometry is not null)
            context.DrawGeometry(top, null, _topGeometry);
        if (bottom is not null && _bottomGeometry is not null)
            context.DrawGeometry(bottom, null, _bottomGeometry);
    }

    private void EnsureGeometries(GeometryKey key)
    {
        if (_topGeometry is not null && _cachedKey == key) return;
        _cachedKey = key;

        var isRight = key.Edge == CardStripeEdge.Right;
        var rTop = key.RoundTop ? key.Radius : 0;
        var rBot = key.RoundBottom ? key.Radius : 0;

        if (!key.Split)
        {
            _topGeometry = BuildSegment(isRight, key.Width, key.StripeWidth, 0, key.Height, rTop, rBot);
            _bottomGeometry = null;
        }
        else
        {
            var mid = Math.Round(key.Height / 2);
            _topGeometry = BuildSegment(isRight, key.Width, key.StripeWidth, 0, mid, rTop, 0);
            _bottomGeometry = BuildSegment(isRight, key.Width, key.StripeWidth, mid, key.Height, 0, rBot);
        }
    }

    private static StreamGeometry BuildSegment(
        bool isRight, double width, double stripeWidth, double y0, double y1, double rTop, double rBot)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();

        if (!isRight)
        {
            ctx.BeginFigure(new Point(0, y0), isFilled: true);
            ctx.LineTo(new Point(stripeWidth + rTop, y0));
            if (rTop > 0)
                ctx.ArcTo(new Point(stripeWidth, y0 + rTop), new Size(rTop, rTop), 0, false, SweepDirection.CounterClockwise);
            ctx.LineTo(new Point(stripeWidth, y1 - rBot));
            if (rBot > 0)
                ctx.ArcTo(new Point(stripeWidth + rBot, y1), new Size(rBot, rBot), 0, false, SweepDirection.CounterClockwise);
            ctx.LineTo(new Point(0, y1));
            ctx.EndFigure(isClosed: true);
        }
        else
        {
            var innerX = width - stripeWidth;
            ctx.BeginFigure(new Point(width, y0), isFilled: true);
            ctx.LineTo(new Point(width, y1));
            ctx.LineTo(new Point(innerX - rBot, y1));
            if (rBot > 0)
                ctx.ArcTo(new Point(innerX, y1 - rBot), new Size(rBot, rBot), 0, false, SweepDirection.CounterClockwise);
            ctx.LineTo(new Point(innerX, y0 + rTop));
            if (rTop > 0)
                ctx.ArcTo(new Point(innerX - rTop, y0), new Size(rTop, rTop), 0, false, SweepDirection.CounterClockwise);
            ctx.EndFigure(isClosed: true);
        }

        return geometry;
    }

    private static bool SameBrush(IBrush? a, IBrush? b) =>
        ReferenceEquals(a, b) ||
        (a is ISolidColorBrush sa && b is ISolidColorBrush sb &&
         sa.Color == sb.Color && Math.Abs(sa.Opacity - sb.Opacity) < 1e-6);
}
