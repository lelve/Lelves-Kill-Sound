using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Lelve;

public sealed class TrayIcon : IDisposable
{
    const int WM_APP = 0x8000, WM_TRAY = WM_APP + 1, WM_SETTINGCHANGE = 0x001A, WM_NULL = 0;
    const int WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const int NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    const int Id = 1;

    readonly IntPtr _hwnd;
    readonly HwndSource _source;
    readonly int _taskbarCreated;
    IntPtr _icon;
    bool _added;
    string _tip = "lelve";

    public event Action? Clicked;

    public string Tip
    {
        get => _tip;
        set
        {
            var tip = value.Length > 120 ? value[..120] : value;
            if (tip == _tip) return;
            _tip = tip;
            var nid = Data(NIF_TIP);
            if (_added) Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
    }

    public Func<(string Text, bool Enabled, Action Run)?[]>? MenuItems;

    public TrayIcon(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd);
        _source.AddHook(Hook);
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        _icon = CreateGlyphIcon();
        Add();
    }

    public POINT? Anchor()
    {
        if (!_added) return null;
        var id = new NOTIFYICONIDENTIFIER { cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(), hWnd = _hwnd, uID = Id };
        if (Shell_NotifyIconGetRect(ref id, out var r) < 0) return null;
        return new POINT { X = (r.Left + r.Right) / 2, Y = (r.Top + r.Bottom) / 2 };
    }

    void Add()
    {
        if (_added) return;
        var nid = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _added = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    NOTIFYICONDATAW Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = Id,
        uFlags = flags,
        uCallbackMessage = WM_TRAY,
        hIcon = _icon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    void RefreshGlyph()
    {
        var old = _icon;
        _icon = CreateGlyphIcon();
        var nid = Data(NIF_ICON);
        if (_added) Shell_NotifyIconW(NIM_MODIFY, ref nid);
        if (old != IntPtr.Zero) DestroyIcon(old);
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAY)
        {
            int m = (int)(lParam.ToInt64() & 0xFFFF);
            if (m == WM_LBUTTONUP) Clicked?.Invoke();
            else if (m is WM_RBUTTONUP or WM_CONTEXTMENU) ShowMenu();
            handled = true;
        }
        else if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            _added = false;
            Add();
        }
        else if (msg == WM_SETTINGCHANGE && lParam != IntPtr.Zero && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet")
        {
            RefreshGlyph();
        }
        return IntPtr.Zero;
    }

    void ShowMenu()
    {
        var items = MenuItems?.Invoke();
        if (items == null) return;
        IntPtr menu = CreatePopupMenu();
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i] is { } it) AppendMenuW(menu, MF_STRING | (it.Enabled ? 0 : MF_GRAYED), (UIntPtr)(i + 1), it.Text);
            else AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        }
        GetCursorPos(out var pt);
        SetForegroundWindow(_hwnd);
        int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        PostMessageW(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
        if (cmd > 0 && items[cmd - 1] is { Enabled: true } chosen) chosen.Run();
    }

    public void Dispose()
    {
        if (_added)
        {
            var nid = Data(0);
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _added = false;
        }
        _source.RemoveHook(Hook);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        _icon = IntPtr.Zero;
    }

    static bool LightTaskbar()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("SystemUsesLightTheme") is int v && v == 1;
    }

    static IntPtr CreateGlyphIcon()
    {
        int size = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        var glyph = LightTaskbar() ? Color.FromRgb(0x1A, 0x1A, 0x1C) : Color.FromRgb(0xF2, 0xF2, 0xF3);

        double s = size / 27.0;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var pen = new Pen(new SolidColorBrush(glyph), 8.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            dc.PushTransform(new TranslateTransform(size / 2.0 - 13 * s, size / 2.0 - 13 * s));
            dc.PushTransform(new ScaleTransform(s, s));
            dc.DrawGeometry(null, pen, Icons.Logo);
            dc.Pop();
            dc.Pop();
        }
        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        var px = new byte[size * size * 4];
        bmp.CopyPixels(px, size * 4, 0);
        for (int i = 0; i < px.Length; i += 4)
        {
            int a = px[i + 3];
            if (a is 0 or 255) continue;
            for (int c = 0; c < 3; c++) px[i + c] = (byte)Math.Min(255, px[i + c] * 255 / a);
        }

        var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32 };
        IntPtr color = CreateDIBSection(IntPtr.Zero, ref bi, 0, out var bits, IntPtr.Zero, 0);
        if (color == IntPtr.Zero) return IntPtr.Zero;
        Marshal.Copy(px, 0, bits, px.Length);
        var maskBits = new byte[((size + 15) / 16) * 2 * size];
        IntPtr mask = CreateBitmap(size, size, 1, 1, maskBits);
        var info = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = color };
        IntPtr icon = CreateIconIndirect(ref info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    const int SM_CXSMICON = 49;
    const uint MF_STRING = 0, MF_GRAYED = 1, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 2, TPM_NONOTIFY = 0x80, TPM_RETURNCMD = 0x100;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public int xHotspot, yHotspot;
        public IntPtr hbmMask, hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll")]
    static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out RECT rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int RegisterWindowMessageW(string name);

    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern IntPtr CreateIconIndirect(ref ICONINFO info);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr CreateBitmap(int w, int h, uint planes, uint bitCount, byte[] bits);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
}
