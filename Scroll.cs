using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Lelve;

public static class SlimScroll
{
    const double Pad = 4;

    public static FrameworkElement Wrap(FrameworkElement content)
    {
        var sv = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        var smooth = new SmoothScroller(sv);

        var thumbBrush = new SolidColorBrush(UI.C(0x38FFFFFF));
        var move = new TranslateTransform();
        var thumb = new Border
        {
            Width = 4,
            CornerRadius = new CornerRadius(2),
            Background = thumbBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 3, 0),
            RenderTransform = move,
            Opacity = 0,
            Cursor = Cursors.Hand,
        };
        var grip = new Border { Width = 12, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, RenderTransform = move };

        var area = new Grid();
        area.Children.Add(sv);
        area.Children.Add(grip);
        area.Children.Add(thumb);

        double track = 0, height = 0;
        void Layout()
        {
            double vh = sv.ViewportHeight, eh = sv.ExtentHeight;
            bool needed = vh > 0 && eh > vh + 0.5;
            thumb.Visibility = grip.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
            if (!needed) return;
            track = sv.ActualHeight - 2 * Pad;
            height = Math.Max(30, track * vh / eh);
            thumb.Height = grip.Height = height;
            move.Y = Pad + (track - height) * sv.VerticalOffset / (eh - vh);
        }
        var fadeTop = new GradientStop(Colors.Black, 0);
        var solidTop = new GradientStop(Colors.Black, 0.04);
        var solidBottom = new GradientStop(Colors.Black, 0.96);
        var fadeBottom = new GradientStop(Colors.Black, 1);
        sv.OpacityMask = new LinearGradientBrush(new GradientStopCollection { fadeTop, solidTop, solidBottom, fadeBottom }, 90);
        void Fade()
        {
            double f = Math.Min(0.2, 18 / Math.Max(1, sv.ActualHeight));
            solidTop.Offset = f;
            solidBottom.Offset = 1 - f;
            fadeTop.Color = sv.VerticalOffset > 0.5 ? Colors.Transparent : Colors.Black;
            fadeBottom.Color = sv.VerticalOffset < sv.ScrollableHeight - 0.5 ? Colors.Transparent : Colors.Black;
        }

        sv.ScrollChanged += (_, _) => { Layout(); Fade(); };
        sv.SizeChanged += (_, _) => { Layout(); Fade(); };

        bool hover = false, drag = false;
        double dragY = 0, dragOffset = 0;
        void Paint()
        {
            Anim.To(thumb, UIElement.OpacityProperty, hover || drag ? 1 : 0, hover || drag ? 140 : 380);
            Anim.Color(thumbBrush, UI.C(drag || grip.IsMouseOver || thumb.IsMouseOver ? 0x70FFFFFFu : 0x38FFFFFFu), 120);
        }
        UI.Hover(area, h => { hover = h; Paint(); });
        UI.Hover(grip, _ => Paint());
        UI.Hover(thumb, _ => Paint());

        void Down(object s, MouseButtonEventArgs e)
        {
            drag = true;
            dragY = e.GetPosition(area).Y;
            dragOffset = sv.VerticalOffset;
            smooth.Stop();
            ((UIElement)s).CaptureMouse();
            e.Handled = true;
            Paint();
        }
        void Move(object s, MouseEventArgs e)
        {
            if (!drag || track <= height) return;
            double dy = e.GetPosition(area).Y - dragY;
            sv.ScrollToVerticalOffset(Math.Clamp(dragOffset + dy * sv.ScrollableHeight / (track - height), 0, sv.ScrollableHeight));
        }
        void Up(object s, MouseButtonEventArgs e)
        {
            if (!drag) return;
            drag = false;
            ((UIElement)s).ReleaseMouseCapture();
            e.Handled = true;
            Paint();
        }
        foreach (var el in new UIElement[] { grip, thumb })
        {
            el.MouseLeftButtonDown += Down;
            el.MouseMove += Move;
            el.MouseLeftButtonUp += Up;
        }
        return area;
    }
}

public sealed class SmoothScroller
{
    readonly ScrollViewer _sv;
    double _target;
    bool _running;
    TimeSpan? _last;

    public SmoothScroller(ScrollViewer sv)
    {
        _sv = sv;
        sv.PreviewMouseWheel += OnWheel;
    }

    void OnWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (!_running) _target = _sv.VerticalOffset;
        _target = Math.Clamp(_target - e.Delta * 0.6, 0, _sv.ScrollableHeight);
        if (_running) return;
        _running = true;
        _last = null;
        CompositionTarget.Rendering += OnFrame;
    }

    void OnFrame(object? sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (_last == now) return;
        double dt = _last.HasValue ? (now - _last.Value).TotalSeconds : 1 / 60.0;
        _last = now;

        double cur = _sv.VerticalOffset;
        double next = cur + (_target - cur) * (1 - Math.Exp(-dt * 14));
        if (Math.Abs(_target - next) < 0.4)
        {
            next = _target;
            Stop();
        }
        _sv.ScrollToVerticalOffset(next);
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }
}
