using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Lelve;

public static class UI
{
    public static readonly FontFamily Font;
    static readonly double FontScale;

    static UI()
    {
        static bool Has(string name) => Fonts.SystemFontFamilies.Any(f => string.Equals(f.Source, name, StringComparison.OrdinalIgnoreCase));
        if (Has("Inter")) { Font = new FontFamily("Inter"); FontScale = 1; }
        else if (Has("Segoe UI Variable Small")) { Font = new FontFamily("Segoe UI Variable Small, Segoe UI"); FontScale = 1.05; }
        else { Font = new FontFamily("Segoe UI"); FontScale = 1.07; }
    }

    public static bool HasInter => FontScale == 1;
    public static FontWeight Title => FontWeights.SemiBold;
    public static FontWeight Label => HasInter ? FontWeights.Medium : FontWeights.Normal;

    public static double Size(double size) => Math.Round(size * FontScale * 4) / 4;

    public static readonly Brush White = Frozen(0xFFF2F2F3);
    public static readonly Brush Text = Frozen(0xFFE9E9EB);
    public static readonly Brush TextDim = Frozen(0xFF8C8C92);
    public static readonly Brush TextFaint = Frozen(0xFF6C6C72);
    public static readonly Brush Ink = Frozen(0xFF0E0E10);
    public static readonly Brush Card = Frozen(0xE0111113);
    public static readonly Brush CardBorder = Frozen(0x16FFFFFF);
    public static readonly Brush Divider = Frozen(0x14FFFFFF);
    public static readonly Brush Field = Frozen(0xFF1D1D20);
    public static readonly Brush Chip = Frozen(0xFF242427);
    public static readonly Brush Popup = Frozen(0xFA161619);
    public static readonly Brush PopupBorder = Frozen(0x22FFFFFF);

    public static Color C(uint argb) =>
        Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    public static SolidColorBrush Frozen(uint argb)
    {
        var b = new SolidColorBrush(C(argb));
        b.Freeze();
        return b;
    }

    public static TextBlock Txt(string s, double size, FontWeight weight, Brush fg) => new()
    {
        Text = s,
        FontSize = Size(size),
        FontWeight = weight,
        Foreground = fg,
        FontFamily = Font,
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static FormattedText Format(string s, double size, Brush brush, Visual v, FontWeight? weight = null) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(Font, FontStyles.Normal, weight ?? Label, FontStretches.Normal),
            Size(size), brush, VisualTreeHelper.GetDpi(v).PixelsPerDip);

    public static void OnClick(FrameworkElement el, Action action)
    {
        el.MouseLeftButtonDown += (_, e) =>
        {
            el.CaptureMouse();
            e.Handled = true;
        };
        el.MouseLeftButtonUp += (_, e) =>
        {
            if (!el.IsMouseCaptured) return;
            el.ReleaseMouseCapture();
            var p = e.GetPosition(el);
            if (p.X >= 0 && p.Y >= 0 && p.X <= el.ActualWidth && p.Y <= el.ActualHeight) action();
            e.Handled = true;
        };
    }

    public static void Hover(FrameworkElement el, Action<bool> onHover)
    {
        el.MouseEnter += (_, _) => onHover(true);
        el.MouseLeave += (_, _) => onHover(false);
    }
}

public static class Anim
{
    public static readonly IEasingFunction Out = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction InOut = Freeze(new CubicEase { EasingMode = EasingMode.EaseInOut });

    static IEasingFunction Freeze(EasingFunctionBase e)
    {
        e.Freeze();
        return e;
    }

    public static void To(IAnimatable target, DependencyProperty dp, double to, double ms,
        double delayMs = 0, IEasingFunction? ease = null, Action? done = null)
    {
        var a = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease ?? Out,
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
        };
        if (done != null) a.Completed += (_, _) => done();
        target.BeginAnimation(dp, a, HandoffBehavior.SnapshotAndReplace);
    }

    public static void Color(SolidColorBrush brush, Color to, double ms) =>
        brush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Out });
}
