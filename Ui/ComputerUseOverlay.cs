using System.Windows.Documents;
using System.Windows.Interop;
using Microsoft.Win32;

namespace SharpAgent.Ui;

internal sealed class ComputerUseOverlay : IDisposable
{
    const int WsPopup = unchecked((int)0x80000000), WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
    const int KeyboardLowLevel = 13, KeyDown = 0x0100, Escape = 0x1B, Injected = 0x10;
    const uint KeepPosition = 0x0010 | 0x0002 | 0x0001, ShowWithoutActivation = KeepPosition | 0x0040;
    static readonly nint Topmost = new(-1);
    internal sealed record ToolActivity(string Glyph, string Label, string? Subject, bool FileReference);
    readonly record struct Progress(string Status, ToolActivity? Activity, string? Text, object? Stream);
    sealed record Panel(HwndSource Source, Shimmer Status, TextBlock Activity, TextBlock Text, ScrollViewer Body);
    readonly Dispatcher _dispatcher;
    readonly Action _stop;
    readonly KeyboardCallback _keyboardCallback;
    readonly DispatcherTimer _panelTimer;
    readonly List<HwndSource> _surfaces = [];
    readonly List<Panel> _panels = [];
    Progress _progress = new("", null, null, null), _pendingProgress;
    DispatcherTimer? _progressTimer;
    long _progressVisibleUntil, _scrollAfter;
    nint _keyboard;
    bool _disposed, _stopQueued;

    public ComputerUseOverlay(Dispatcher dispatcher, Action stop)
    {
        _dispatcher = dispatcher;
        _stop = stop;
        _keyboardCallback = OnKeyboard;
        Rebuild();
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        _panelTimer = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => MaintainPanels(), dispatcher);
    }

    void DisplayChanged(object? sender, EventArgs e) => _dispatcher.InvokeAsync(Rebuild);

    void Rebuild()
    {
        if (_disposed) return;
        CloseSurfaces();
        if (_keyboard == 0) _keyboard = SetWindowsHookEx(KeyboardLowLevel, _keyboardCallback, GetModuleHandle(null), 0);
        List<PixelRect> monitors = [];
        EnumDisplayMonitors(0, 0, (nint monitor, nint dc, ref PixelRect bounds, nint data) =>
        {
            monitors.Add(bounds);
            return true;
        }, 0);
        try
        {
            foreach (var screen in monitors)
            {
                int size = Math.Min(screen.Width, screen.Height);
                int width = Math.Min(size / 3, Math.Clamp(size / 16, 36, 96));
                if (width <= 0) continue;
                ShowSurface(new(screen.Left, screen.Top, screen.Left + width, screen.Bottom), CreateGlow(Dock.Left));
                ShowSurface(new(screen.Right - width, screen.Top, screen.Right, screen.Bottom), CreateGlow(Dock.Right));
                var top = ShowSurface(new(screen.Left, screen.Top, screen.Right, screen.Top + width), CreateGlow(Dock.Top));
                ShowSurface(new(screen.Left, screen.Bottom - width, screen.Right, screen.Bottom), CreateGlow(Dock.Bottom));
                ShowPanel(screen, VisualTreeHelper.GetDpi(top.RootVisual));
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            CloseSurfaces();
            App.LogError(ex);
        }
        if (_surfaces.Count == 0) RemoveKeyboardHook();
    }

    HwndSource ShowSurface(PixelRect bounds, FrameworkElement visual, SizeToContent sizing = SizeToContent.Manual)
    {
        var parameters = new HwndSourceParameters("Sharp Agent · Computer Use", bounds.Width, bounds.Height)
        {
            WindowStyle = WsPopup, ExtendedWindowStyle = WsExTransparent | WsExToolWindow | WsExNoActivate,
            UsesPerPixelOpacity = true, TreatAsInputRoot = false,
        };
        parameters.SetPosition(bounds.Left, bounds.Top);
        var source = new HwndSource(parameters) { SizeToContent = sizing };
        _surfaces.Add(source);
        source.RootVisual = visual;
        WindowEffects.ExcludeFromCapture(source.Handle);
        if (!SetWindowPos(source.Handle, Topmost, 0, 0, 0, 0, ShowWithoutActivation))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return source;
    }

    void ShowPanel(PixelRect screen, DpiScale dpi)
    {
        const int panelWidth = 520;
        int width = Math.Min(screen.Width, (int)Math.Ceiling((panelWidth + 16) * dpi.DpiScaleX));
        int left = screen.Left + (screen.Width - width) / 2;
        var status = new Shimmer
        {
            FontFamily = Theme.Ui, FontSize = 14, IsActive = true, AlwaysAnimate = true, TextWrapping = TextWrapping.Wrap,
        };
        var activity = new TextBlock
        {
            FontFamily = Theme.Ui, FontSize = 14, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new(0, 6, 0, 0),
        }.Paint(TextBlock.ForegroundProperty, "TextMuted");
        var text = new TextBlock
        {
            FontFamily = Theme.Ui, FontSize = 14, LineHeight = 23, TextWrapping = TextWrapping.Wrap, Margin = new(0, 6, 0, 0),
        }.Paint(TextBlock.ForegroundProperty, "TextSoft");
        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            Content = new StackPanel { Children = { activity, text } },
        };
        var background = new Border { CornerRadius = new(12), BorderThickness = new(1), Opacity = .88 }
            .Paint(Border.BackgroundProperty, "Raised").Paint(Border.BorderBrushProperty, "RaisedLine");
        DockPanel.SetDock(status, Dock.Top);
        var content = new DockPanel { Margin = new(13, 9, 13, 9), Children = { status, body } };
        var panel = new Grid
        {
            MaxWidth = panelWidth, Margin = new(8, 10, 8, 0), VerticalAlignment = VerticalAlignment.Top,
            Children = { background, content },
        };
        var root = new Grid
        {
            Width = width / dpi.DpiScaleX, MaxHeight = Math.Max(32, screen.Height / dpi.DpiScaleY - 12),
            ClipToBounds = true, UseLayoutRounding = true, IsHitTestVisible = false, Children = { panel },
        };
        var source = ShowSurface(new(left, screen.Top, left + width, screen.Top + 1), root, SizeToContent.Height);
        var view = new Panel(source, status, activity, text, body);
        _panels.Add(view);
        ApplyProgress(view, resetScroll: true);
    }

    public void SetProgress(string status, ToolActivity? activity = null, string? text = null, bool immediately = false, object? stream = null)
    {
        if (_disposed) return;
        _pendingProgress = new(status.TrimEnd('…', '.'), activity, text, stream);
        long delay = _progressVisibleUntil - Environment.TickCount64;
        if (immediately || delay <= 0 || _pendingProgress == _progress || (activity != null && activity != _progress.Activity) ||
            (stream != null && stream == _progress.Stream))
        {
            ShowPendingProgress();
            return;
        }
        if (_progressTimer?.IsEnabled == true) return;
        var interval = TimeSpan.FromMilliseconds(delay);
        _progressTimer ??= new(interval, DispatcherPriority.Background, (_, _) => ShowPendingProgress(), _dispatcher);
        _progressTimer.Interval = interval;
        _progressTimer.Start();
    }

    void ShowPendingProgress()
    {
        _progressTimer?.Stop();
        if (_disposed || _progress == _pendingProgress) return;
        bool resetScroll = _progress.Status != _pendingProgress.Status || _progress.Activity != _pendingProgress.Activity || _progress.Stream != _pendingProgress.Stream;
        if (resetScroll) _scrollAfter = Environment.TickCount64 + 1_800;
        _progress = _pendingProgress;
        int length = Math.Max((_progress.Activity?.Label.Length ?? 0) + (_progress.Activity?.Subject?.Length ?? 0), _progress.Text?.Length ?? 0);
        int visibleMs = length > 0 ? Math.Clamp(Math.Min(length, 160) * 32, 3_000, 5_000) : 1_500;
        _progressVisibleUntil = Environment.TickCount64 + visibleMs;
        foreach (var panel in _panels) ApplyProgress(panel, resetScroll);
    }

    void ApplyProgress(Panel panel, bool resetScroll)
    {
        panel.Status.SetAnimatedText(_progress.Status, animate: true);
        panel.Text.Text = _progress.Text ?? "";
        panel.Text.Visibility = _progress.Text == null ? Visibility.Collapsed : Visibility.Visible;
        panel.Body.Visibility = _progress.Activity == null && _progress.Text == null ? Visibility.Collapsed : Visibility.Visible;
        if (!resetScroll) return;
        panel.Activity.Inlines.Clear();
        panel.Activity.Visibility = _progress.Activity == null ? Visibility.Collapsed : Visibility.Visible;
        if (_progress.Activity is { } activity)
        {
            panel.Activity.Inlines.Add(new Run(activity.Glyph) { FontFamily = Theme.Icons, FontSize = 16, BaselineAlignment = BaselineAlignment.Center });
            panel.Activity.Inlines.Add(new Run("  " + activity.Label));
            if (!string.IsNullOrWhiteSpace(activity.Subject))
            {
                panel.Activity.Inlines.Add(new Run("  "));
                var subject = new Run(activity.Subject.ReplaceLineEndings(" "));
                if (activity.FileReference) ChatLinks.StyleFileReference(subject);
                panel.Activity.Inlines.Add(subject);
            }
        }
        panel.Body.ScrollToTop();
    }

    void MaintainPanels()
    {
        if (_panels.Count == 0) return;
        if (Environment.TickCount64 >= _scrollAfter)
            foreach (var panel in _panels)
                if (panel.Body.VerticalOffset < panel.Body.ScrollableHeight)
                    panel.Body.ScrollToVerticalOffset(Math.Min(panel.Body.ScrollableHeight, panel.Body.VerticalOffset + 5));
        int remaining = _panels.Count;
        for (var window = GetTopWindow(0); window != 0; window = GetWindow(window, 2))
        {
            if (_panels.Any(panel => panel.Source.Handle == window))
            {
                if (--remaining == 0) return;
            }
            else if (IsWindowVisible(window)) break;
        }
        foreach (var panel in _panels) SetWindowPos(panel.Source.Handle, Topmost, 0, 0, 0, 0, KeepPosition);
    }

    static Border CreateGlow(Dock side)
    {
        var blue = (Color)Application.Current.Resources["ComputerBlue"];
        var (x1, y1, x2, y2) = side switch
        {
            Dock.Left => (0, 0, 1, 0),
            Dock.Right => (1, 0, 0, 0),
            Dock.Top => (0, 0, 0, 1),
            _ => (0, 1, 0, 0),
        };
        var brush = new LinearGradientBrush
        {
            StartPoint = new(x1, y1), EndPoint = new(x2, y2), Opacity = .7,
            GradientStops = { new(blue, 0), new(blue, .11), new(blue with { A = 155 }, .48), new(blue with { A = 0 }, 1) },
        };
        var pulse = new DoubleAnimation(.3, 1, TimeSpan.FromSeconds(2))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(pulse, 30);
        brush.BeginAnimation(Brush.OpacityProperty, pulse);
        return new() { Background = brush, IsHitTestVisible = false };
    }

    void CloseSurfaces()
    {
        foreach (var source in _surfaces) source.Dispose();
        _surfaces.Clear();
        _panels.Clear();
    }

    nint OnKeyboard(int code, nint message, nint data)
    {
        // KBDLLHOOKSTRUCT starts with the virtual key, scan code, then flags.
        if (_disposed || code != 0 || message != KeyDown || Marshal.ReadInt32(data) != Escape || (Marshal.ReadInt32(data, 8) & Injected) != 0 ||
            GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0 ||
            GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0)
            return CallNextHookEx(0, code, message, data);
        if (!_stopQueued)
        {
            _stopQueued = true;
            _dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)(() =>
            {
                _stopQueued = false;
                if (!_disposed) _stop();
            }));
        }
        return 1;
    }

    void RemoveKeyboardHook()
    {
        if (_keyboard == 0) return;
        UnhookWindowsHookEx(_keyboard);
        _keyboard = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _panelTimer.Stop();
        _progressTimer?.Stop();
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        RemoveKeyboardHook();
        CloseSurfaces();
    }

    [StructLayout(LayoutKind.Sequential)]
    readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    delegate bool MonitorCallback(nint monitor, nint dc, ref PixelRect bounds, nint data);
    delegate nint KeyboardCallback(int code, nint message, nint data);

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern nint GetTopWindow(nint window);
    [DllImport("user32.dll")] static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint SetWindowsHookEx(int kind, KeyboardCallback callback, nint module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint GetModuleHandle(string? name);
}
