using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private int _desktopLyricIndex = -1;
    private bool IsDesktopLyricsEnabled => _settings.DesktopLyricsOnMinimize == true;
    private bool DesktopOpen => _desktopLyricsWindow?.IsVisible == true;
    private bool DesktopOptionsVisible => DesktopSettingsPage.Visibility == Visibility.Visible;

    private void BindDesktopLyricsTray(TrayIconService tray)
    {
        tray.DesktopLyricsState = () => (DesktopOpen, _settings.DesktopLyricsClickThrough);
        tray.ToggleLyricsRequested += () => Dispatcher.BeginInvoke(() => SetDesktopLyricsEnabled(!DesktopOpen, false));
        tray.ToggleLyricLockRequested += () => Dispatcher.BeginInvoke(() =>
            SetDesktopLyricsClickThrough(!_settings.DesktopLyricsClickThrough));
    }

    private void DesktopLyricsToggleBtn_Click(object sender, RoutedEventArgs e) =>
        SetDesktopLyricsEnabled(!DesktopOpen, true);

    private void DesktopLyricsToggleBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SetDesktopLyricsClickThrough(!_settings.DesktopLyricsClickThrough);
        ShowToast(_settings.DesktopLyricsClickThrough ? "桌面歌词已锁定" : "桌面歌词已解锁");
    }

    private void DesktopEnableSwitch_Click(object sender, RoutedEventArgs e) =>
        SetDesktopLyricsEnabled(DesktopEnableSwitch.IsChecked == true, false);

    private void SetDesktopLyricsEnabled(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsOnMinimize = enabled;
        AppSettingsService.Save(_settings);
        if (enabled) ShowDesktopLyricsWindow();
        else _desktopLyricsWindow?.Hide();
        if (_isInLowPowerBackground)
            _player.SetBackgroundMode(true, keepLyricTicks: enabled);
        UpdateDesktopLyricsToggleVisual();
        if (showToast) ShowToast(enabled ? "已开启桌面歌词" : "已关闭桌面歌词");
    }

    private void DesktopClickThroughSwitch_Click(object sender, RoutedEventArgs e) =>
        SetDesktopLyricsClickThrough(DesktopClickThroughSwitch.IsChecked == true);

    private void SetDesktopLyricsClickThrough(bool enabled)
    {
        _settings.DesktopLyricsClickThrough = enabled;
        DesktopClickThroughSwitch.IsChecked = enabled;
        _desktopLyricsWindow?.SetClickThrough(enabled);
        AppSettingsService.Save(_settings);
    }

    private void UpdateDesktopLyricsToggleVisual()
    {
        bool on = DesktopOpen;
        DesktopEnableSwitch.IsChecked = on;
        DesktopLyricsToggleBtn.ToolTip = on ? "关闭桌面歌词" : "开启桌面歌词";
        System.Windows.Automation.AutomationProperties.SetName(DesktopLyricsToggleBtn, (string)DesktopLyricsToggleBtn.ToolTip);
        DesktopLyricsToggleBtn.BorderBrush = on ? ThemeBrush("ThemeTrackFillBrush") : Brushes.Transparent;
        DesktopLyricsToggleBtn.Foreground = ThemeBrush(on ? "ThemeTextPrimary" : "ThemeIconFill");
    }

    private void ShowDesktopLyricsWindow()
    {
        if (DesktopOpen)
        {
            _desktopLyricsWindow!.EnsureTopmostNoActivate();
            return;
        }
        if (_desktopLyricsWindow == null)
        {
            var desktop = _desktopLyricsWindow = new DesktopLyricsWindow();
            desktop.PrevRequested += () => PrevBtn_Click(this, new RoutedEventArgs());
            desktop.PlayPauseRequested += () => PlayPauseBtn_Click(this, new RoutedEventArgs());
            desktop.NextRequested += () => NextBtn_Click(this, new RoutedEventArgs());
            desktop.ClickThroughRequested += () => SetDesktopLyricsClickThrough(true);
            desktop.RestoreMainRequested += RestoreFromTray;
            desktop.HideRequested += () => SetDesktopLyricsEnabled(false, false);
            desktop.Closing += (_, e) =>
            {
                if (_isReallyExiting) return;
                e.Cancel = true;
                SetDesktopLyricsEnabled(false, false);
            };
            desktop.SettingsRequested += () =>
            {
                RestoreFromTray();
                OpenDesktopSettings(fromPreferences: false);
            };
            desktop.ConfigChanged += () =>
            {
                AppSettingsService.Save(_settings);
                if (DesktopOptionsVisible)
                {
                    (DesktopOptionsHost.Content as DesktopLyricsSettings)?.Refresh();
                    UpdateDesktopPreview();
                }
            };
        }
        _desktopLyricsWindow.ApplySettings(_settings, restore: true);
        _desktopLyricsWindow.PreviewSettings(DesktopOptionsVisible);
        _desktopLyricsWindow.SetPlayState(_player.IsPlaying);
        if (_lyricsReleased) ReloadLyricsIfReleased();
        else if (!_lyricsLoading && _lyrics.Count == 0 && _player.CurrentTrack is TrackItem current)
            _ = LoadLyricsAsync(current, _playTrackCts?.Token ?? CancellationToken.None);
        _desktopLyricsWindow.Show();
        UpdateDesktopLyricsToggleVisual();
        CheckDesktopLyricsFullscreen();
        _desktopLyricsWindow.EnsureTopmostNoActivate();
        SyncDesktopLyricsContent(_player.CurrentTrack);
    }

    private void SyncDesktopLyricsContent(TrackItem? track)
    {
        if (_desktopLyricsWindow?.IsVisible != true) return;
        _desktopLyricIndex = -1;
        if (_lyrics.Count > 0 && !_lyrics[0].IsTimed)
        {
            _desktopLyricsWindow.SetLyricsList([], track);
            return;
        }
        try
        {
            var saved = _lyrics.Count > 0 && track != null ? _library.GetLyric(track) : null;
            _desktopLyricsWindow.SetLyricsList(_lyrics, track, saved);
        }
        catch (Exception error) when (error is SQLite.SQLiteException or System.Text.Json.JsonException or FormatException)
        {
            DiagnosticLogger.Warn("DesktopLyrics", error.GetType().Name);
            _desktopLyricsWindow.SetLyricsList(_lyrics, track);
        }
        UpdateDesktopLyricPosition(_pendingResumeTrack != null ? TimeSpan.FromSeconds(_pendingResumeSeconds) : _player.Position);
    }

    private void UpdateDesktopLyricPosition(TimeSpan pos)
    {
        if (_lyrics.Count > 0 && !_lyrics[0].IsTimed) return;
        // The desktop overlay uses the audio clock, including seeks and user offsets.
        if (_desktopLyricIndex >= _lyrics.Count ||
            (_desktopLyricIndex >= 0 && _lyrics[_desktopLyricIndex].Time > pos) ||
            (_desktopLyricIndex + 1 < _lyrics.Count && _lyrics[_desktopLyricIndex + 1].Time <= pos))
        {
            int lo = 0, hi = _lyrics.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (_lyrics[mid].Time <= pos) lo = mid + 1;
                else hi = mid;
            }
            _desktopLyricIndex = lo - 1;
        }
        _desktopLyricsWindow?.SetPosition(_desktopLyricIndex, pos);
    }

    // The main window's occlusion test also counts maximized apps. Desktop lyrics
    // should disappear only for true fullscreen on the lyric window's own monitor.
    private void CheckDesktopLyricsFullscreen()
    {
        if (_desktopLyricsWindow is not { IsVisible: true } desktop) return;
        desktop.SetFullscreen(_settings.DesktopLyrics.HideInFullscreen && CoversLyricMonitor(desktop));
    }

    private bool CoversLyricMonitor(Window desktop)
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || !GetWindowRect(fg, out var rect)) return false;
        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;
        var monitor = MonitorFromWindow(new WindowInteropHelper(desktop).Handle, 2);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != MonitorFromWindow(fg, 2) || !GetMonitorInfo(monitor, ref info)) return false;
        var cls = _fgClassBuf.AsSpan(0, GetClassName(fg, _fgClassBuf, _fgClassBuf.Length));
        if (cls.SequenceEqual("Progman") || cls.SequenceEqual("WorkerW") || cls.SequenceEqual("Shell_TrayWnd")) return false;
        var screen = info.rcMonitor;
        return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }

    private void DesktopSettings_Click(object sender, RoutedEventArgs e) => OpenDesktopSettings(fromPreferences: true);

    private void OpenDesktopSettings(bool fromPreferences)
    {
        ActionPopup.IsOpen = false;
        PreferencesScroll.Visibility = SourceSettingsScroll.Visibility = Visibility.Collapsed;
        DesktopSettingsPage.Visibility = Visibility.Visible;
        DesktopSettingsScroll.ScrollToTop();
        SettingsBackBtn.Visibility = fromPreferences ? Visibility.Visible : Visibility.Collapsed;
        SettingsTitleText.Margin = new Thickness(fromPreferences ? 42 : 0, 0, 42, 0);
        SettingsTitleText.Text = "桌面歌词";
        DesktopEnableSwitch.IsChecked = DesktopOpen;
        DesktopClickThroughSwitch.IsChecked = _settings.DesktopLyricsClickThrough;
        if (DesktopOptionsHost.Content is not DesktopLyricsSettings options)
        {
            options = new DesktopLyricsSettings(_settings);
            options.Changed += () =>
            {
                _desktopLyricsWindow?.ApplySettings(_settings);
                UpdateDesktopPreview();
            };
            DesktopOptionsHost.Content = options;
        }
        options.Refresh();
        _desktopLyricsWindow?.PreviewSettings(true);
        UpdateDesktopPreview();
        ShowSettingsOverlay();
    }

    private void UpdateDesktopPreview()
    {
        bool vertical = _settings.DesktopLyricsStyle == "Vertical";
        double fontSize = DesktopLyricOptions.FontSize(_settings);
        DesktopPreview.Height = vertical ? Math.Clamp(fontSize * 6.8, 164, 220)
            : Math.Clamp(fontSize * 2.8 + _settings.DesktopLyrics.Gap / 4, 104, 250);
        DesktopPreview.Suspend(false);
        DesktopPreview.Configure(_settings);
        DesktopPreview.SetLines([
            new("夜色正温柔", "A gentle night", [new(0, 2, 0, 800), new(2, 3, 800, 1200)], 2000)
        ], "", "");
        DesktopPreview.SetPosition(0, 3180);
    }

    private void LeaveDesktopSettings()
    {
        if (!DesktopOptionsVisible) return;
        DesktopSettingsPage.Visibility = Visibility.Collapsed;
        (DesktopOptionsHost.Content as DesktopLyricsSettings)?.Flush();
        _desktopLyricsWindow?.PreviewSettings(false);
        CheckDesktopLyricsFullscreen();
    }
}
