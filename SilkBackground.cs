using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace Lelve;

public static class SilkBackground
{
    const double Period = 10000;

    public static FrameworkElement Create()
    {
        var rect = new Rectangle { IsHitTestVisible = false };
        var shader = RenderCapability.IsPixelShaderVersionSupported(3, 0) ? SilkShader.Compile() : null;
        if (shader == null)
        {
            rect.Fill = new LinearGradientBrush(Color.FromRgb(34, 34, 36), Color.FromRgb(14, 14, 15), 35);
            return rect;
        }

        rect.Fill = Brushes.White;
        var fx = new SilkEffect(shader);
        rect.Effect = fx;

        double t = 0, pending = 0;
        TimeSpan? last = null;
        void Tick(object? s, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (last == now) return;
            double dt = last.HasValue ? (now - last.Value).TotalSeconds : 0;
            last = now;
            pending += Math.Min(dt, 0.1);
            if (pending < 1.0 / 31 && fx.Anim.Y == rect.ActualWidth) return;
            t = (t + pending) % Period;
            pending = 0;
            fx.Anim = new Point4D(t, rect.ActualWidth, rect.ActualHeight, 0);
        }
        bool running = false;
        void Sync()
        {
            bool want = rect.IsVisible;
            if (want == running) return;
            running = want;
            if (want) { last = null; CompositionTarget.Rendering += Tick; }
            else CompositionTarget.Rendering -= Tick;
        }
        rect.IsVisibleChanged += (_, _) => Sync();
        rect.Unloaded += (_, _) => { running = false; CompositionTarget.Rendering -= Tick; };
        return rect;
    }
}

public sealed class SilkEffect : ShaderEffect
{
    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(SilkEffect), 0);
    public static readonly DependencyProperty AnimProperty = DependencyProperty.Register(
        nameof(Anim), typeof(Point4D), typeof(SilkEffect),
        new UIPropertyMetadata(new Point4D(0, 864, 606, 0), PixelShaderConstantCallback(0)));

    public SilkEffect(PixelShader shader)
    {
        PixelShader = shader;
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(AnimProperty);
    }

    public Point4D Anim { get => (Point4D)GetValue(AnimProperty); set => SetValue(AnimProperty, value); }
}

public static class SilkShader
{
    const string Hlsl = @"
sampler2D Input : register(s0);
float4 A : register(c0);

float Fold(float2 p, float t)
{
    float yw = p.y + 0.10 * sin(p.x * 2.3 + t * 0.31) + 0.06 * sin(p.x * 4.1 - p.y * 2.0 - t * 0.23);
    float xw = p.x + 0.08 * sin(p.y * 3.0 + t * 0.19);
    float h = 0.55 * sin(yw * 8.5 + 1.5 * sin(xw * 1.9 + t * 0.27) + t * 0.12);
    h += 0.28 * sin(yw * 14.0 - xw * 2.6 + 0.9 * sin(xw * 3.3 - t * 0.21) - t * 0.17);
    h += 0.18 * sin((xw * 1.2 + yw) * 6.0 + t * 0.14);
    h += 0.07 * sin(yw * 27.0 + xw * 4.0 + t * 0.30);
    return h;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float t = A.x;
    float scale = 1.6 / A.z;
    float2 p = uv * A.yz * scale;
    float e = scale;

    float h0 = Fold(p, t);
    float hx = ddx(h0) / e;
    float hy = ddy(h0) / e;
    float3 n = normalize(float3(-0.15 * hx, -0.15 * hy, 1.0));

    float3 L = normalize(float3(-0.3, -0.8, 0.5));
    float3 H = normalize(L + float3(0, 0, 1));
    float nd = saturate(dot(n, L));
    float nh = saturate(dot(n, H));
    float v = 0.062 + 0.06 * pow(nd, 1.5) + 0.07 * pow(nh, 6.0) + 0.16 * pow(nh, 60.0);

    float a = tex2D(Input, uv).a;
    return float4(v * a, v * a, v * 1.02 * a, a);
}";

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ID3DBlob
    {
        [PreserveSig] IntPtr GetBufferPointer();
        [PreserveSig] IntPtr GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
    static extern int D3DCompile(byte[] srcData, IntPtr srcDataSize,
        [MarshalAs(UnmanagedType.LPStr)] string sourceName, IntPtr defines, IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out ID3DBlob? code, out ID3DBlob? errorMsgs);

    public static PixelShader? Compile()
    {
        try
        {
            var src = Encoding.ASCII.GetBytes(Hlsl);
            const uint OptimizationLevel3 = 1u << 15;
            int hr = D3DCompile(src, (IntPtr)src.Length, "silk.hlsl", IntPtr.Zero, IntPtr.Zero,
                "main", "ps_3_0", OptimizationLevel3, 0, out var code, out _);
            if (hr < 0 || code == null) return null;
            var bytes = new byte[(int)code.GetBufferSize()];
            Marshal.Copy(code.GetBufferPointer(), bytes, 0, bytes.Length);
            var ps = new PixelShader();
            ps.SetStreamSource(new MemoryStream(bytes));
            return ps;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException or InvalidOperationException)
        {
            return null;
        }
    }
}
