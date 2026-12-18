using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace Lelve;

public sealed class MainWindow : Window
{
    public const double PanelW = 300, PanelH = 420;
    const double HeaderH = 48;
    const double CornerMargin = 12;

    readonly Grid _root;
    readonly Grid _shell;
    readonly TranslateTransform _rise = new();
    readonly List<UIElement> _fadeIn = new();
    FrameworkElement _logo = null!;
    SoundSlot[] _slots = Array.Empty<SoundSlot>();
    string _statusLine = "";
    GameSounds? _game;
    TrayIcon? _tray;
    IntPtr _hwnd;
    bool _userMoved, _introPlayed;
    long _lastDeactivate;

    public MainWindow()
    {
        Title = "lelve";
        Width = PanelW;
        Height = PanelH;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = new SolidColorBrush(Color.FromRgb(14, 14, 15));
        FontFamily = UI.Font;
        UseLayoutRounding = true;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        _root = new Grid { ClipToBounds = true };
        _root.Children.Add(SilkBackground.Create());

        _shell = new Grid { RenderTransform = _rise };
        _shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderH) });
        _shell.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _shell.Children.Add(BuildHeader());
        var body = SlimScroll.Wrap(BuildSounds());
        Grid.SetRow(body, 1);
        _shell.Children.Add(body);
        _fadeIn.Add(body);
        _shell.CacheMode = new BitmapCache { SnapsToDevicePixels = true };
        _root.Children.Add(_shell);

        Content = _root;

        _root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 1 || e.ButtonState != MouseButtonState.Pressed) return;
            double x = Left, y = Top;
            DragMove();
            if (Math.Abs(Left - x) > 0.5 || Math.Abs(Top - y) > 0.5) _userMoved = true;
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) HidePanel();
        };
        Deactivated += (_, _) => _lastDeactivate = Environment.TickCount64;

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            MakeToolWindow();
            RoundCorners();
            HwndSource.FromHwnd(_hwnd).AddHook(Hook);
            _tray = new TrayIcon(_hwnd);
            _tray.Clicked += TogglePanel;
            _tray.MenuItems = () => new (string, bool, Action)?[]
            {
                (_statusLine, false, () => { }),
                null,
                (IsVisible ? "Hide panel" : "Open panel", true, () => { if (IsVisible) HidePanel(); else ShowPanel(); }),
                ("Move to corner", _userMoved, () => { MoveToCorner(); if (!IsVisible) ShowPanel(); }),
                null,
                ("Exit", true, Quit),
            };
            MoveToCorner();
            _game = new GameSounds(_slots, Dispatcher);
            _game.StatusChanged += ShowStatus;
            ShowStatus(_game.Status, _game.Detail);
            _game.Start();
        };
        Closed += (_, _) =>
        {
            _game?.Dispose();
            _tray?.Dispose();
        };

        _root.Opacity = 0;
        foreach (var el in _fadeIn) el.Opacity = 0;
        var logoMove = new TranslateTransform(PanelW / 2 - 26.5, PanelH / 2 - HeaderH / 2);
        var logoScale = new ScaleTransform(3, 3);
        _logo.RenderTransformOrigin = new Point(0.5, 0.5);
        _logo.RenderTransform = new TransformGroup { Children = { logoScale, logoMove } };
        Loaded += (_, _) =>
        {
            _introPlayed = true;
            Anim.To(_root, OpacityProperty, 1, 380);
            Anim.To(logoMove, TranslateTransform.XProperty, 0, 650, 420, Anim.InOut);
            Anim.To(logoMove, TranslateTransform.YProperty, 0, 650, 420, Anim.InOut);
            Anim.To(logoScale, ScaleTransform.ScaleXProperty, 1, 650, 420, Anim.InOut);
            Anim.To(logoScale, ScaleTransform.ScaleYProperty, 1, 650, 420, Anim.InOut);
            foreach (var el in _fadeIn) Anim.To(el, OpacityProperty, 1, 420, 860);
        };
    }

    public void ShowPanel()
    {
        if (!_userMoved) MoveToCorner();
        bool wasHidden = !IsVisible;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (wasHidden && _introPlayed)
        {
            _root.Opacity = 0;
            _rise.Y = 10;
            Anim.To(_root, OpacityProperty, 1, 170);
            Anim.To(_rise, TranslateTransform.YProperty, 0, 260);
        }
    }

    public void HidePanel() => Hide();

    void TogglePanel()
    {
        bool inFront = IsActive || Environment.TickCount64 - _lastDeactivate < 400;
        if (IsVisible && inFront) HidePanel();
        else ShowPanel();
    }

    void Quit() => Close();

    void MoveToCorner()
    {
        if (_hwnd == IntPtr.Zero) return;
        var anchor = _tray?.Anchor() ?? new TrayIcon.POINT();
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(MonitorFromPoint(anchor, MONITOR_DEFAULTTOPRIMARY), ref mi)) return;
        GetWindowRect(_hwnd, out var wr);
        int w = wr.Right - wr.Left, h = wr.Bottom - wr.Top;
        int m = (int)Math.Round(CornerMargin * GetDpiForWindow(_hwnd) / 96.0);
        var mon = mi.rcMonitor;
        var wa = mi.rcWork;
        int x = wa.Right - w - m, y = wa.Bottom - h - m;
        if (wa.Left > mon.Left) x = wa.Left + m;
        if (wa.Top > mon.Top) y = wa.Top + m;
        SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        _userMoved = false;
    }

    IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SETTINGCHANGE = 0x001A, WM_DISPLAYCHANGE = 0x007E, SPI_SETWORKAREA = 0x002F;
        if ((msg == WM_SETTINGCHANGE && wParam.ToInt64() == SPI_SETWORKAREA) || msg == WM_DISPLAYCHANGE)
            if (!_userMoved) Dispatcher.BeginInvoke(new Action(MoveToCorner));
        return IntPtr.Zero;
    }

    FrameworkElement BuildHeader()
    {
        var header = new Grid { Background = Brushes.Transparent, Margin = new Thickness(16, 0, 9, 0) };
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2) return;
            MoveToCorner();
            e.Handled = true;
        };

        var (logo, _) = Icons.Make(Icons.Logo, 21, UI.White, stroke: true, thickness: 7.6, gridW: 26, gridH: 26);
        logo.HorizontalAlignment = HorizontalAlignment.Left;
        logo.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(logo);
        _logo = logo;

        var title = UI.Txt("Kill Sounds", 15, UI.Title, UI.Text);
        title.Margin = new Thickness(31, 0, 0, 1);
        title.HorizontalAlignment = HorizontalAlignment.Left;
        header.Children.Add(title);
        _fadeIn.Add(title);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(ChromeButton(Icons.Minus, HidePanel));
        header.Children.Add(buttons);
        _fadeIn.Add(buttons);
        return header;
    }

    static FrameworkElement ChromeButton(Geometry icon, Action click)
    {
        var (box, path) = Icons.Make(icon, 12, UI.TextDim, stroke: true, thickness: 1.7);
        var bg = new SolidColorBrush(Colors.Transparent);
        var btn = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(7), Background = bg,
            Child = box, Cursor = Cursors.Hand, Margin = new Thickness(2, 0, 0, 0),
        };
        UI.Hover(btn, h =>
        {
            path.Stroke = h ? UI.Text : UI.TextDim;
            Anim.Color(bg, UI.C(h ? 0x16FFFFFFu : 0x00FFFFFFu), 120);
        });
        UI.OnClick(btn, click);
        return btn;
    }

    void ShowStatus(GepStatus status, string detail)
    {
        string game = detail.Length > 0 ? detail : "the game";
        _statusLine = status switch
        {
            GepStatus.Connected => $"Live in {game}",
            GepStatus.Connecting => "Connecting to the game",
            GepStatus.NoOverwolf => "GEP files missing",
            GepStatus.Rejected => "Blocked by the game",
            _ => "Waiting for a game",
        };
        if (_tray != null) _tray.Tip = "lelve: " + _statusLine;
    }

    FrameworkElement BuildSounds()
    {
        var slots = new[]
        {
            new SoundSlot("headshot", "Headshot"),
            new SoundSlot("kill", "Kill"),
            new SoundSlot("hit", "Hit"),
        };
        SoundSettings.Load(slots);
        _slots = slots;
        void Save()
        {
            SoundSettings.Save(slots);
            _game?.Preload();
        }

        var stack = new StackPanel { Margin = new Thickness(12, 0, 12, 10) };
        foreach (var slot in slots)
        {
            var card = new SoundCard(slot, Save);
            if (stack.Children.Count > 0) card.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(card);
        }
        return stack;
    }

    void MakeToolWindow()
    {
        const int GWL_EXSTYLE = -20;
        const long WS_EX_TOOLWINDOW = 0x80, WS_EX_APPWINDOW = 0x40000;
        long ex = GetWindowLongPtrW(_hwnd, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, new IntPtr((ex | WS_EX_TOOLWINDOW) & ~WS_EX_APPWINDOW));
    }

    void RoundCorners()
    {
        int round = 2;
        int border = 0x00303030;
        try
        {
            DwmSetWindowAttribute(_hwnd, 33, ref round, sizeof(int));
            DwmSetWindowAttribute(_hwnd, 34, ref border, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    const uint MONITOR_DEFAULTTOPRIMARY = 1;
    const uint SWP_NOSIZE = 0x1, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(TrayIcon.POINT pt, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtrW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);
}
