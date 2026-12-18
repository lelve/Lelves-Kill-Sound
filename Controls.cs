using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Lelve;

public abstract class Animated : FrameworkElement
{
    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double), typeof(Animated),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
}

public sealed class ChipButton : Border
{
    readonly SolidColorBrush _bg = new(UI.C(0xFF242427));

    public ChipButton(string text, Action click)
    {
        Height = 22;
        Padding = new Thickness(9, 0, 9, 0);
        CornerRadius = new CornerRadius(6);
        Background = _bg;
        Cursor = Cursors.Hand;
        VerticalAlignment = VerticalAlignment.Center;
        Child = UI.Txt(text, 12.5, UI.Label, UI.Text);
        UI.Hover(this, _ => Paint());
        UI.OnClick(this, click);
    }

    void Paint() => Anim.Color(_bg, UI.C(IsMouseOver ? 0xFF2E2E32u : 0xFF242427u), 140);
}

public sealed class LoudnessSlider : Animated
{
    const double LabelW = 74, ValueW = 44;
    double _value;
    bool _drag, _hover;

    public event Action? Pressed;

    public event Action<double>? Changed;

    public event Action? Committed;

    public LoudnessSlider(double value)
    {
        _value = value;
        Progress = value / 100;
        Height = 26;
    }

    double TrackL => LabelW;
    double TrackR => ActualWidth - ValueW;

    protected override void OnMouseEnter(MouseEventArgs e) { _hover = true; InvalidateVisual(); }
    protected override void OnMouseLeave(MouseEventArgs e) { _hover = false; InvalidateVisual(); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        Cursor = _drag || p.X >= TrackL - 10 ? Cursors.Hand : null;
        if (_drag) SetFromX(p.X, animate: false);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        var p = e.GetPosition(this);
        if (p.X < TrackL - 10) return;
        _drag = true;
        CaptureMouse();
        Pressed?.Invoke();
        SetFromX(p.X, animate: true);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!_drag) return;
        _drag = false;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
        Committed?.Invoke();
    }

    void SetFromX(double x, bool animate)
    {
        double f = Math.Clamp((x - TrackL) / Math.Max(1, TrackR - TrackL), 0, 1);
        double v = Math.Round(f * 100);
        if (animate) Anim.To(this, ProgressProperty, v / 100, 160);
        else
        {
            BeginAnimation(ProgressProperty, null);
            Progress = v / 100;
        }
        if (v != _value)
        {
            _value = v;
            Changed?.Invoke(v);
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, cy = ActualHeight / 2;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, ActualHeight));

        var label = UI.Format("Loudness", 13, UI.Text, this);
        dc.DrawText(label, new Point(0, cy - label.Height / 2));
        var value = UI.Format($"{_value:0}%", 13, UI.Text, this);
        dc.DrawText(value, new Point(w - value.Width, cy - value.Height / 2));

        double l = TrackL, r = TrackR;
        double x = l + Math.Clamp(Progress, 0, 1) * (r - l);
        dc.DrawRoundedRectangle(UI.Frozen(0xFF39393D), null, new Rect(l, cy - 1.5, r - l, 3), 1.5, 1.5);
        dc.DrawRoundedRectangle(UI.White, null, new Rect(l, cy - 1.5, Math.Max(3, x - l), 3), 1.5, 1.5);

        double ro = _drag ? 7 : _hover ? 6.6 : 6;
        double kx = Math.Clamp(x, l + ro, r - ro);
        dc.DrawEllipse(UI.White, null, new Point(kx, cy), ro, ro);
        dc.DrawEllipse(UI.Ink, null, new Point(kx, cy), ro - 2.4, ro - 2.4);
    }
}
