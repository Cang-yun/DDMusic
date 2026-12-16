using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SWP_NOMOVE = 0x0002;
    private const int SWP_NOSIZE = 0x0001;
    private const int SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out ScreenPoint point);
    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }

    private readonly DispatcherTimer _lockedHover = new() { Interval = TimeSpan.FromMilliseconds(125) };
    private AppSettings _settings = new();
    private DesktopLyricOptions StyleOptions => _settings.DesktopLyrics;
    private string _mode = "";
    private bool _locked, _playing, _fullscreen, _hidden, _hovered, _hoverDim, _previewing;
    private Point? _drag;
    private bool _browsing;
    private readonly Brush _hitArea;
    internal bool Suppressed => _hidden;
    public event Action? PrevRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? ClickThroughRequested;
    public event Action? RestoreMainRequested;
    public event Action? HideRequested;
    public event Action? SettingsRequested;
    public event Action? ConfigChanged;

    public DesktopLyricsWindow()
    {
        InitializeComponent();
        _hitArea = Background;
        _lockedHover.Tick += (_, _) =>
        {
            if (!GetCursorPos(out var cursor)) return;
            var pos = PointFromScreen(new Point(cursor.X, cursor.Y));
            DimText(new Rect(RenderSize).Contains(pos));
        };
        SourceInitialized += (_, _) => ApplyWin32ExStyles();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                ShowTools(false, instant: true);
                if (IsMouseCaptured) ReleaseMouseCapture();
            }
            UpdateVisibilityState();
        };
        Lyrics.SizeChanged += (_, _) => UpdateEdgeMask();
        Closed += (_, _) => { _lockedHover.Stop(); Lyrics.Suspend(true); };
        LostMouseCapture += (_, _) => _drag = null;
    }

    internal void ApplySettings(AppSettings settings, bool restore = false)
    {
        _settings = settings;
        if (restore || _mode != settings.DesktopLyricsStyle)
        {
            _mode = settings.DesktopLyricsStyle;
            var wa = SystemParameters.WorkArea;
            (double width, double height) = _mode switch
            {
                "Classic" => (settings.DesktopLyricsWidth, settings.DesktopLyricsHeight),
                "Vertical" => (StyleOptions.VerticalWidth, StyleOptions.VerticalHeight),
                _ => (settings.DesktopLyricsImmersiveWidth, settings.DesktopLyricsImmersiveHeight)
            };
            Width = Math.Clamp(width, MinWidth, Math.Max(MinWidth, Math.Min(MaxWidth, wa.Width)));
            Height = Math.Clamp(height, MinHeight, Math.Max(MinHeight, Math.Min(MaxHeight, wa.Height)));
            var classic = _mode == "Classic";
            double x = settings.DesktopLyricsLeft ?? (classic ? wa.Left + (wa.Width - Width) / 2 : wa.Right - Width - 28);
            double y = settings.DesktopLyricsTop ?? (classic ? wa.Bottom - Height - 36 : wa.Top + (wa.Height - Height) / 2);
            // Keep secondary monitor positions. Rescue a window from a disconnected display.
            double left = SystemParameters.VirtualScreenLeft, top = SystemParameters.VirtualScreenTop;
            Left = Math.Clamp(x, left, Math.Max(left, left + SystemParameters.VirtualScreenWidth - Width));
            Top = Math.Clamp(y, top, Math.Max(top, top + SystemParameters.VirtualScreenHeight - Height));
        }
        MinWidth = StyleOptions.PlaybackControls ? 336 : 264;
        ControlBar.VerticalAlignment = _mode == "Immersive" && StyleOptions.AnchorStart
            ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        Lyrics.Configure(settings);
        if (_hoverDim) Lyrics.Opacity = .06;
        UpdateEdgeMask();
        PlaybackControls.Visibility = StyleOptions.PlaybackControls ? Visibility.Visible : Visibility.Collapsed;
        PinBtn.BorderBrush = StyleOptions.Pin ? (Brush)FindResource("ThemeTrackFillBrush") : Brushes.Transparent;
        PinBtn.ToolTip = StyleOptions.Pin ? "取消置顶" : "置顶";
        Topmost = StyleOptions.Pin;
        SetClickThrough(settings.DesktopLyricsClickThrough);
    }

    internal void SetLyricsList(IReadOnlyList<LyricLine> lines, TrackItem? track, LocalLibrary.SavedLyric? saved = null)
    {
        var data = DesktopWordTiming.Build(lines, saved?.Value?.WordLyric, saved?.OffsetMs ?? 0);
        Lyrics.SetLines(data, string.IsNullOrWhiteSpace(track?.Name) ? AppInfo.Name : track.Name, track?.Artists ?? "");
    }

    internal void SetPosition(int index, TimeSpan position) => Lyrics.SetPosition(index, (int)position.TotalMilliseconds);

    public void SetClickThrough(bool enabled)
    {
        _locked = enabled;
        IsHitTestVisible = !enabled;
        if (enabled)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            ShowTools(false, instant: true);
            Lyrics.ResumeFollow();
        }
        UpdateVisibilityState();
        ApplyWin32ExStyles();
    }

    private void ApplyWin32ExStyles()
    {
        // A layered window needs non-zero alpha in the drag area only when unlocked.
        Background = _hidden || _locked ? Brushes.Transparent : _hitArea;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        long flags = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64() | WS_EX_TOOLWINDOW;
        flags = _locked || _hidden ? flags | WS_EX_TRANSPARENT : flags & ~WS_EX_TRANSPARENT;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(flags));
    }

    public void EnsureTopmostNoActivate()
    {
        if (!StyleOptions.Pin) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetPlayState(bool isPlaying)
    {
        _playing = isPlaying;
        Lyrics.SetPlaying(isPlaying);
        DeskPlayPauseIcon.Data = (Geometry)FindResource(isPlaying ? "IconPauseGeometry" : "IconPlayGeometry");
        UpdateVisibilityState();
    }

    internal void SetFullscreen(bool fullscreen)
    {
        if (_fullscreen == fullscreen) return;
        _fullscreen = fullscreen;
        UpdateVisibilityState();
    }

    internal void PreviewSettings(bool preview)
    {
        _previewing = preview;
        UpdateVisibilityState();
    }

    private void UpdateVisibilityState()
    {
        bool hide = !_previewing && ((_fullscreen && StyleOptions.HideInFullscreen) ||
            (!_playing && StyleOptions.HideWhenPaused && !_hovered));
        if (hide != _hidden)
        {
            _hidden = hide;
            if (hide) ShowTools(false, instant: true);
            Surface.IsHitTestVisible = !hide;
            Fade(Surface, hide ? 0 : 1);
            ApplyWin32ExStyles();
        }
        _lockedHover.IsEnabled = _locked && IsVisible && !hide && StyleOptions.HideOnHover;
        if (!_lockedHover.IsEnabled) DimText(_hovered && StyleOptions.HideOnHover && !hide);
        Lyrics.Suspend(hide || !IsVisible);
    }

    private static void Fade(UIElement element, double opacity, bool instant = false)
    {
        double from = element.Opacity;
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = opacity;
        if (!instant && Math.Abs(from - opacity) > .01)
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(from, opacity, TimeSpan.FromMilliseconds(160))
                { FillBehavior = FillBehavior.Stop });
    }

    private void DimText(bool dim)
    {
        if (dim == _hoverDim) return;
        _hoverDim = dim;
        Fade(Lyrics, dim ? .06 : Math.Clamp(_settings.DesktopLyricsOpacity, .06, 1));
    }

    // Fade boundary fragments and leave the center of the lyric stationary while tools appear.
    private void UpdateEdgeMask()
    {
        if (_mode == "Classic") { Lyrics.OpacityMask = null; return; }
        bool vertical = _mode == "Vertical";
        double span = Math.Max(1, vertical ? Lyrics.ActualWidth : Lyrics.ActualHeight);
        double edge = Math.Min(.1, 18 / span);
        double inset = _hovered && !vertical ? Math.Min(.32, 38 / span) : 0;
        double first = ControlBar.VerticalAlignment == VerticalAlignment.Top ? inset : 0;
        double last = ControlBar.VerticalAlignment == VerticalAlignment.Bottom ? 1 - inset : 1;
        var mask = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new(0, 0), EndPoint = vertical ? new(span, 0) : new(0, span)
        };
        mask.GradientStops.Add(new(Colors.Transparent, first));
        mask.GradientStops.Add(new(Colors.Black, first + edge));
        mask.GradientStops.Add(new(Colors.Black, last - edge));
        mask.GradientStops.Add(new(Colors.Transparent, last));
        mask.Freeze();
        Lyrics.OpacityMask = mask;
    }

    private void ShowTools(bool visible, bool instant = false)
    {
        _hovered = visible;
        UpdateEdgeMask();
        Fade(HoverFrame, visible ? 1 : 0, instant);
        Fade(ControlBar, visible ? 1 : 0, instant);
        ControlBar.IsHitTestVisible = visible;
        DimText(visible && StyleOptions.HideOnHover);
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        if (!_locked && !_hidden) ShowTools(true);
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_locked || IsMouseCaptured) return;
        ShowTools(false);
        UpdateVisibilityState();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_locked || _hidden) return;
        if (e.ClickCount == 2) { RestoreMainRequested?.Invoke(); return; }
        _drag = e.GetPosition(this);
        _browsing = _mode != "Classic" && Lyrics.OnText(e.GetPosition(Lyrics));
        CaptureMouse();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(this);
        var delta = pos - start;
        if (delta.Length < 2) return;
        if (_browsing)
        {
            Lyrics.Browse(_mode == "Vertical" ? delta.X : -delta.Y);
            _drag = pos;
        }
        else
        {
            Left += delta.X;
            Top += delta.Y;
        }
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag == null) return;
        ReleaseMouseCapture();
        if (!_browsing) SaveBounds();
        if (!IsMouseOver) ShowTools(false);
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_locked || _hidden) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) ChangeFont(Math.Sign(e.Delta) * 2);
        else Lyrics.Browse(-e.Delta * .55);
        e.Handled = true;
    }

    private void SaveBounds()
    {
        _settings.DesktopLyricsLeft = Left;
        _settings.DesktopLyricsTop = Top;
        switch (_mode)
        {
            case "Classic": (_settings.DesktopLyricsWidth, _settings.DesktopLyricsHeight) = (Width, Height); break;
            case "Vertical": (StyleOptions.VerticalWidth, StyleOptions.VerticalHeight) = (Width, Height); break;
            default: (_settings.DesktopLyricsImmersiveWidth, _settings.DesktopLyricsImmersiveHeight) = (Width, Height); break;
        }
        ConfigChanged?.Invoke();
    }

    private void Resize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        string sides = (string)((Thumb)sender).Tag;
        if (sides.Contains("Left"))
        {
            double w = Math.Clamp(Width - e.HorizontalChange, MinWidth, MaxWidth);
            Left += Width - w;
            Width = w;
        }
        if (sides.Contains("Right")) Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        if (sides.Contains("Top"))
        {
            double h = Math.Clamp(Height - e.VerticalChange, MinHeight, MaxHeight);
            Top += Height - h;
            Height = h;
        }
        if (sides.Contains("Bottom")) Height = Math.Clamp(Height + e.VerticalChange, MinHeight, MaxHeight);
    }

    private void Resize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        SaveBounds();
        if (!IsMouseOver) ShowTools(false);
    }

    private void RefreshOptions()
    {
        ApplySettings(_settings);
        ConfigChanged?.Invoke();
    }

    private void ChangeFont(double delta)
    {
        DesktopLyricOptions.SetFontSize(_settings, DesktopLyricOptions.FontSize(_settings) + delta);
        RefreshOptions();
    }

    private void ChangeOpacity(double delta)
    {
        _settings.DesktopLyricsOpacity = Math.Clamp(Math.Round(_settings.DesktopLyricsOpacity + delta, 2), .06, 1);
        RefreshOptions();
    }

    private void Pin_Click(object sender, RoutedEventArgs e) { StyleOptions.Pin = !StyleOptions.Pin; RefreshOptions(); }
    private void Smaller_Click(object sender, RoutedEventArgs e) => ChangeFont(-1);
    private void Larger_Click(object sender, RoutedEventArgs e) => ChangeFont(1);
    private void Dim_Click(object sender, RoutedEventArgs e) => ChangeOpacity(-.1);
    private void Bright_Click(object sender, RoutedEventArgs e) => ChangeOpacity(.1);
    private void Prev_Click(object sender, RoutedEventArgs e) => PrevRequested?.Invoke();
    private void Play_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void Lock_Click(object sender, RoutedEventArgs e) => ClickThroughRequested?.Invoke();
    private void Settings_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();
    private void Close_Click(object sender, RoutedEventArgs e) => HideRequested?.Invoke();
}
