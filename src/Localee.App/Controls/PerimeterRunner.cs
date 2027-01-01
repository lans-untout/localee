using System;
using System.Windows;
using System.Windows.Media;

namespace Localee.App.Controls;

/// <summary>
/// Thin indeterminate loader that runs a single light segment clockwise around the border:
/// left to right on top, down on the right, right to left on the bottom, then up on the left.
/// </summary>
public sealed class PerimeterRunner : FrameworkElement
{
    private const double LoopDurationMs = 1900.0;
    private const double SegmentFraction = 0.16;

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive),
        typeof(bool),
        typeof(PerimeterRunner),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender, OnIsActiveChanged));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(PerimeterRunner),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(PerimeterRunner),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private DateTime _startedUtc = DateTime.UtcNow;
    private double _progress;
    private bool _subscribed;

    public PerimeterRunner()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public Brush Stroke
    {
        get => (Brush)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    private static void OnIsActiveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var runner = (PerimeterRunner)d;
        if (runner.IsActive)
        {
            runner._startedUtc = DateTime.UtcNow;
            runner._progress = 0;
        }

        runner.UpdateSubscription();
        runner.InvalidateVisual();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateSubscription();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
    }

    private void UpdateSubscription()
    {
        var shouldRun = IsActive && IsLoaded;
        if (shouldRun && !_subscribed)
        {
            if (_startedUtc == default)
            {
                _startedUtc = DateTime.UtcNow;
            }

            CompositionTarget.Rendering += OnRendering;
            _subscribed = true;
        }
        else if (!shouldRun && _subscribed)
        {
            Unsubscribe();
        }
    }

    private void Unsubscribe()
    {
        if (_subscribed)
        {
            CompositionTarget.Rendering -= OnRendering;
            _subscribed = false;
        }
    }

    private void OnRendering(object sender, EventArgs e)
    {
        if (!IsActive)
        {
            return;
        }

        var elapsedMs = (DateTime.UtcNow - _startedUtc).TotalMilliseconds;
        _progress = (elapsedMs % LoopDurationMs) / LoopDurationMs;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (!IsActive || ActualWidth <= 4 || ActualHeight <= 4)
        {
            return;
        }

        var thickness = Math.Max(1.0, StrokeThickness);
        var pad = (thickness / 2.0) + 1.0;
        var width = ActualWidth - (2.0 * pad);
        var height = ActualHeight - (2.0 * pad);
        if (width <= 4 || height <= 4)
        {
            return;
        }

        var perimeter = 2.0 * (width + height);
        var segment = perimeter * SegmentFraction;
        var start = _progress * perimeter;
        var end = start + segment;
        var corners = new[] { width, width + height, (2.0 * width) + height, perimeter };

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(PointAt(start, pad, width, height), false, false);
            foreach (var corner in corners)
            {
                for (var wrap = 0; wrap < 2; wrap++)
                {
                    var distance = corner + (wrap * perimeter);
                    if (distance > start && distance < end)
                    {
                        ctx.LineTo(PointAt(distance, pad, width, height), true, false);
                    }
                }
            }

            ctx.LineTo(PointAt(end, pad, width, height), true, false);
        }

        geometry.Freeze();
        var brush = Stroke ?? Brushes.DeepSkyBlue;
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private static Point PointAt(double distance, double pad, double width, double height)
    {
        var perimeter = 2.0 * (width + height);
        var d = distance % perimeter;
        if (d < width)
        {
            return new Point(pad + d, pad);
        }

        if (d < width + height)
        {
            return new Point(pad + width, pad + (d - width));
        }

        if (d < (2.0 * width) + height)
        {
            return new Point(pad + width - (d - width - height), pad + height);
        }

        return new Point(pad, pad + height - (d - (2.0 * width) - height));
    }
}
