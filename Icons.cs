using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Lelve;

public static class Icons
{
    static Geometry G(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }

    public static readonly Geometry Crosshair = G("M8,0.9 V4.3 M8,11.7 V15.1 M0.9,8 H4.3 M11.7,8 H15.1 M2.7,8 A5.3,5.3 0 1 1 13.3,8 A5.3,5.3 0 1 1 2.7,8 Z");
    public static readonly Geometry Layers = G("M8,1.6 L14.6,4.9 L8,8.2 L1.4,4.9 Z M1.4,8.1 L8,11.4 L14.6,8.1 M1.4,11.2 L8,14.5 L14.6,11.2");
    public static readonly Geometry Sliders = G("M3.2,1.5 V14.5 M8,1.5 V14.5 M12.8,1.5 V14.5 M1.4,10.4 H5 M6.2,5.2 H9.8 M11,9.2 H14.6");
    public static readonly Geometry UpDown = G("M5,6.2 L8,3.2 L11,6.2 M5,9.8 L8,12.8 L11,9.8");
    public static readonly Geometry Check = G("M3.6,8.4 L6.6,11.3 L12.4,5");
    public static readonly Geometry Close = G("M3.5,3.5 L12.5,12.5 M12.5,3.5 L3.5,12.5");
    public static readonly Geometry Minus = G("M3.5,8 H12.5");

    public static readonly Geometry Play = G("M4.6,2.6 C4.6,2 5.2,1.7 5.7,2 L13.6,7.3 C14.1,7.6 14.1,8.4 13.6,8.7 L5.7,14 C5.2,14.3 4.6,14 4.6,13.4 Z");
    public static readonly Geometry Stop = G("M4,5 C4,4.4 4.4,4 5,4 H11 C11.6,4 12,4.4 12,5 V11 C12,11.6 11.6,12 11,12 H5 C4.4,12 4,11.6 4,11 Z");

    public static readonly Geometry Eye = G("F0 M8,3 C4.3,3 1.6,5.5 0.6,8 C1.6,10.5 4.3,13 8,13 C11.7,13 14.4,10.5 15.4,8 C14.4,5.5 11.7,3 8,3 Z M8,5.1 A2.9,2.9 0 1 1 8,10.9 A2.9,2.9 0 1 1 8,5.1 Z M8,6.6 A1.4,1.4 0 1 1 8,9.4 A1.4,1.4 0 1 1 8,6.6 Z");
    public static readonly Geometry Cog = Gear(8, 8, 8, 7.6, 5.6, 2.3);

    public static readonly Geometry Logo = G("M7,4.75 V16.25 C7,19.75 8.5,21.25 12,21.25 H19.5");

    public static Geometry Gear(double cx, double cy, int teeth, double rOuter, double rInner, double rHole)
    {
        var sg = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var ctx = sg.Open())
        {
            double step = 2 * Math.PI / teeth;
            double topHalf = step * 0.17, baseHalf = step * 0.29;
            Point Pt(double r, double a) => new(cx + r * Math.Cos(a), cy + r * Math.Sin(a));

            for (int i = 0; i < teeth; i++)
            {
                double a = i * step - Math.PI / 2;
                if (i == 0) ctx.BeginFigure(Pt(rInner, a - baseHalf), true, true);
                ctx.LineTo(Pt(rOuter, a - topHalf), true, true);
                ctx.ArcTo(Pt(rOuter, a + topHalf), new Size(rOuter, rOuter), 0, false, SweepDirection.Clockwise, true, true);
                ctx.LineTo(Pt(rInner, a + baseHalf), true, true);
                ctx.ArcTo(Pt(rInner, a + step - baseHalf), new Size(rInner, rInner), 0, false, SweepDirection.Clockwise, true, true);
            }

            ctx.BeginFigure(new Point(cx + rHole, cy), true, true);
            ctx.ArcTo(new Point(cx - rHole, cy), new Size(rHole, rHole), 0, false, SweepDirection.Clockwise, true, false);
            ctx.ArcTo(new Point(cx + rHole, cy), new Size(rHole, rHole), 0, false, SweepDirection.Clockwise, true, false);
        }
        sg.Freeze();
        return sg;
    }

    public static (Viewbox Box, Path Path) Make(Geometry g, double size, Brush brush, bool stroke = false,
        double thickness = 1.6, double gridW = 16, double gridH = 16)
    {
        var path = new Path { Data = g, Width = gridW, Height = gridH };
        if (stroke)
        {
            path.Stroke = brush;
            path.StrokeThickness = thickness;
            path.StrokeStartLineCap = PenLineCap.Round;
            path.StrokeEndLineCap = PenLineCap.Round;
            path.StrokeLineJoin = PenLineJoin.Round;
        }
        else
        {
            path.Fill = brush;
        }
        var box = new Viewbox
        {
            Width = size,
            Height = size * gridH / gridW,
            Child = path,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        return (box, path);
    }
}
