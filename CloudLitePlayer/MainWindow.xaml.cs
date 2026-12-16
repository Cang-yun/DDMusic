using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Effects;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow : Window
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private readonly AudioPlayerService _player = new();
    private readonly ImageCacheService _imageCache;
    private readonly TaskbarPreviewService _taskbarPreview;
    private readonly PlaybackRevisions _playbackRevisions = new();
    private int _prefetchRevision; // 队列、播放模式或当前曲目变化；音质失效按源记录。
    private readonly DispatcherTimer _memoryTrimTimer;
    private readonly DispatcherTimer _idleTrimTimer;
    private readonly DispatcherTimer _fullscreenWatchTimer;
    private readonly char[] _fgClassBuf = new char[64];
    private bool _isOccludedByFullscreenApp;
    private bool _isInLowPowerBackground;
    private TrayIconService? _trayIcon;
    private GlobalHotkeyService? _globalHotkeys;
    private HotkeyAction? _recordingHotkeyAction;
    private uint _showInstanceMsg;
    private bool _isHiddenToTray;
    private bool _isReallyExiting;
    private DateTime _lastUserInputUtc = DateTime.UtcNow;
    private DateTime _lastIdleTrimUtc = DateTime.MinValue;
    private AppSettings _settings = AppSettingsService.Load();
    private AmbientPalette _lastCoverPalette = new();
    private bool _initializingSettings = true;

    private readonly ObservableCollection<PlaylistItem> _createdPlaylists = [];
    private readonly ObservableCollection<AlbumItem> _collectedAlbums = [];
    private readonly ObservableCollection<TrackItem> _artistTopSongs9 = [];
    private readonly ObservableCollection<AlbumItem> _artistAlbums = [];
    // 曲目列表整批替换（List + 重新赋 ItemsSource），而不是对 ObservableCollection 逐个 Add：
    // 上千首歌逐个 Add 会触发上千次 CollectionChanged，切页时肉眼可见地卡。
    private List<TrackItem> _currentTracks = [];
    private List<TrackItem> _allTracksInView = [];

    // 最近播放记录（持久化到本地 JSON，0ms 秒开，支持跨音源）
    private List<TrackItem> _recentTracks = [];
    private static string RecentTracksPath => Path.Combine(
        MediaIdentity.DataDirectory,
        "recent_tracks.json");


    private bool _isSidebarDrawerOpen;
    private List<LyricLine> _lyrics = [];
    private bool _lyricsBound;
    private (MusicSource Source, long Id)? _lastUiTrack;
    private string _activeViewKey = string.Empty;
    private string _queueSourceName = string.Empty;

    private bool _isDraggingSlider;
    private double _currentProgressRatio;
    private bool _isLyricsViewOpen;
    private bool _isImmersiveIdle;
    private int _activeLyricIndex = -1;
    private DesktopLyricsWindow? _desktopLyricsWindow;
    private int _desktopLyricIndex = -1;
    private readonly DispatcherTimer _idleHideTimer;
    private Point _lastMousePos;

    // Pure GPU composition-thread smooth scrolling for lyrics
    private double _targetLyricOffset;
    private double _currentLyricOffset;
    private bool _isRenderHooked;
    private DateTime _manualScrollUntil = DateTime.MinValue;

    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _playTrackCts;
    private TrackItem? _pendingResumeTrack;
    private double _pendingResumeSeconds;
    private long _lastProgressSaveTickMs;
    private string _lastSavedQueueKey = string.Empty;
    private SmtcService? _smtc;

    // 共享冻结缓动函数：避免每次动画在 UI 线程分配新对象，同时允许 WPF 合成线程走零拷贝快速路径
    private static readonly CubicEase SharedEaseOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly CubicEase SharedEaseInOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseInOut });
    private static readonly CubicEase SharedEaseInCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseIn });
    private static readonly QuarticEase SharedEaseOutQuart = FreezeEase(new QuarticEase { EasingMode = EasingMode.EaseOut });
    private static readonly ExponentialEase SharedEaseOutExpo = FreezeEase(new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 });
    private static readonly BackEase SharedBackEaseOut = FreezeEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 });

    // 冻结画刷单例：消除高频交互/切歌/弹窗时的非冻结 Freezable 堆分配与合成器订阅开销
    private static Brush ThemeBrush(string key) => (Brush)Application.Current.FindResource(key);
    private static readonly SolidColorBrush BrushLikeIdleWhite = FreezeBrush(Color.FromArgb(165, 211, 215, 220));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T FreezeEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    // --- 2026-12 优化：内存裁剪 / 并发导航 / 过滤防抖 / 上报收尾 ---
    private int _memoryTrimming;                 // 0 = 空闲，1 = 已有一个裁剪任务在跑
    private int _loadingGeneration;              // LoadingOverlay 代际，防止旧请求关掉新请求的遮罩
    private CancellationTokenSource? _filterCts; // 过滤框防抖
    private bool _skeletonActive;                // 骨架屏是否正在展示
    private int _lastProgressSecond = -1;
    private string _lastTotalTimeText = string.Empty;
    private bool _ambientPaused;

    public MainWindow()
    {
        _settings.CoverCacheLimitMB = ImageCacheService.NormalizeLimit(_settings.CoverCacheLimitMB);
        _imageCache = new ImageCacheService(_settings.CoverCacheLimitMB);
        AsyncImage.CacheService = _imageCache;
        InitializeComponent();
        _taskbarPreview = new TaskbarPreviewService(this,
            () => PrevBtn_Click(this, new RoutedEventArgs()),
            () => PlayPauseBtn_Click(this, new RoutedEventArgs()),
            () => NextBtn_Click(this, new RoutedEventArgs()));

        BindLibraryLists();
        FavAlbumsList.ItemsSource = _collectedAlbums;
        ArtistTopSongsGrid.ItemsSource = _artistTopSongs9;
        ArtistAlbumsGrid.ItemsSource = _artistAlbums;
        TracksListBox.ItemsSource = _currentTracks;
        BindSourceScrolling();
        LyricsItemsControl.ItemsSource = null;

        ApplyAntiBandingDither();
        InitializeHome();
        UpdateLyricsTranslationVisual();

        // The 13 DIP CJK captions need a one-pixel baseline correction at 100% only.
        void AlignTrackCaptions(DpiScale dpi) =>
            HeroActionRow.Resources["TrackCaptionInset"] = dpi.DpiScaleY == 1
                ? new Thickness(0, 1, 0, -1) : new Thickness();

        SourceInitialized += (_, _) =>
        {
            AlignTrackCaptions(VisualTreeHelper.GetDpi(this));
            if (PresentationSource.FromVisual(this) is HwndSource src)
            {
                src.AddHook(WndProcHook);
                _trayIcon = new TrayIconService(src.Handle, () => _player.IsPlaying);
                _trayIcon.RestoreRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
                _trayIcon.PlayPauseRequested += () => Dispatcher.BeginInvoke(() => PlayPauseBtn_Click(this, new RoutedEventArgs()));
                _trayIcon.NextTrackRequested += () => Dispatcher.BeginInvoke(() => NextBtn_Click(this, new RoutedEventArgs()));
                _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitFromTray);
                _trayIcon.Show(AppInfo.Name);

                _globalHotkeys = new GlobalHotkeyService(src.Handle);
                _globalHotkeys.HotkeyPressed += action => Dispatcher.BeginInvoke(() => HandleGlobalHotkeyAction(action));
                ApplyGlobalHotkeys(showConflictToast: false);

                _smtc = new SmtcService();
                if (_smtc.Initialize(src.Handle))
                {
                    _smtc.PlayRequested += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (_pendingResumeTrack != null || !_player.IsPlaying)
                            PlayPauseBtn_Click(this, new RoutedEventArgs());
                    });
                    _smtc.PauseRequested += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (_player.IsPlaying)
                            PlayPauseBtn_Click(this, new RoutedEventArgs());
                    });
                    _smtc.NextRequested += () => Dispatcher.BeginInvoke(() => NextBtn_Click(this, new RoutedEventArgs()));
                    _smtc.PreviousRequested += () => Dispatcher.BeginInvoke(() => PrevBtn_Click(this, new RoutedEventArgs()));
                }

                _showInstanceMsg = App.RegisterWindowMessageW(App.ShowInstanceMessageName);
                ApplyGlassMaterialStyling();
            }
            if (Application.Current != null)
                Application.Current.SessionEnding += (_, _) => _isReallyExiting = true;
        };

        SearchBox.TextChanged += (_, _) =>
        {
            bool empty = string.IsNullOrWhiteSpace(SearchBox.Text);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            SearchClearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        };

        _player.TrackChanged += OnTrackChanged;
        _player.PlayStateChanged += OnPlayStateChanged;
        _player.PositionUpdated += OnPositionUpdated;
        _player.PlaybackError += msg => Dispatcher.Invoke(() =>
        {
            if (_startingTrackCts == null) ShowToast($"播放失败：{msg}");
        });
        _player.RequestPlayTrack += track => Dispatcher.Invoke(async () =>
            await PlayTrackAsync(track, _player.GetResumePosition(track)?.TotalSeconds ?? 0, _player.IsAutomaticAdvance));
        _player.GaplessTrackAdvanced += track => Dispatcher.Invoke(async () => await OnGaplessTrackAdvancedAsync(track));
        _player.RequestNextPrefetch += next => Dispatcher.Invoke(async () => await PrefetchUpcomingAsync(next));
        _player.PlaybackOrderChanged += OnPlaybackOrderChanged;
        _player.StreamReconnectRequested += (track, resumePos) => Dispatcher.Invoke(async () => await ReconnectCurrentTrackAsync(track, resumePos));

        Loaded += MainWindow_Loaded;
        LocationChanged += (_, _) => RefreshCurrentMonitorHz();
        DpiChanged += (_, e) =>
        {
            AlignTrackCaptions(e.NewDpi);
            RefreshCurrentMonitorHz(force: true);
        };
        Deactivated += (_, _) => SetImmersiveCursorHidden(false);

        _idleHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3.5)
        };
        _idleHideTimer.Tick += (_, _) =>
        {
            _idleHideTimer.Stop();
            if (_isLyricsViewOpen && !_isDraggingSlider && ShouldAutoHideImmersiveControlsNow)
            {
                SetImmersiveIdleState(true);
            }
        };

        // Periodic gentle memory trim keeps long-running footprint ultra low.
        // 最小化时连工作集一起回收（用户认可“关掉一些东西、内存变小”）；
        // 前台使用时只做后台 GC，不动工作集，免得引起周期性掉帧。
        _memoryTrimTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(45)
        };
        _memoryTrimTimer.Tick += (_, _) =>
        {
            // 前台打开歌词页时不强制触发全代 GC，避免造成 45 秒一次的周期性卡顿
            if (_isLyricsViewOpen && !_isInLowPowerBackground)
                return;
            TrimIdleMemory(trimWorkingSet: _isInLowPowerBackground);
        };
        _memoryTrimTimer.Start();

        _idleTrimTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _idleTrimTimer.Tick += (_, _) => TryTrimWhenIdle();
        _idleTrimTimer.Start();

        // 每 2 秒极轻量检测一次前台是否有游戏/浏览器进入全屏（<0.02ms，零分配），
        // 只要全屏应用遮挡了播放器，即使未手动点最小化也自动切入低功耗瘦身模式（8-20MB / <0.5% CPU）
        _fullscreenWatchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _fullscreenWatchTimer.Tick += (_, _) => CheckFullscreenOcclusion();
        _fullscreenWatchTimer.Start();

        PreviewMouseWheel += Window_PreviewMouseWheel;
        PreviewKeyDown += Window_PreviewKeyDown;

        LoadAndApplySettings();
    }

    private void LoadAndApplySettings()
    {
        _initializingSettings = true;
        RepairFailedToggle.IsChecked = _settings.RepairFailedTracks;
        SkipFailedToggle.IsChecked = _settings.SkipFailedTracks;
        AutoUpdateToggle.IsChecked = _settings.CheckUpdatesAtStartup;
        _scripts.ActiveLxResolverId = _settings.ActiveLxResolverId;
        _player.PauseFadeMs = _settings.PauseFadeMs;

        _settings.UltraLowMemoryMode = false;
        _settings.EnableAmbientMotion = true;
        ChkLyricBlur.IsChecked = _settings.EnableLyricBlur;
        if (ChkCoverRhythm != null)
            ChkCoverRhythm.IsChecked = _settings.EnableCoverRhythm;
        if (ChkLyricsVisualizer != null)
            ChkLyricsVisualizer.IsChecked = _settings.EnableLyricsVisualizer;
        if (ChkAutoHideMaster != null)
            ChkAutoHideMaster.IsChecked = _settings.AutoHideImmersiveControls;
        if (ChkAutoHideLyrics != null)
            ChkAutoHideLyrics.IsChecked = _settings.AutoHideOnLyricsPage;
        if (ChkAutoHideCoverFocus != null)
            ChkAutoHideCoverFocus.IsChecked = _settings.AutoHideOnCoverFocusPage;
        if (AutoHideSubPanel != null)
            AutoHideSubPanel.Visibility = _settings.AutoHideImmersiveControls ? Visibility.Visible : Visibility.Collapsed;
        if (ChkGlobalHotkeys != null)
            ChkGlobalHotkeys.IsChecked = _settings.EnableGlobalHotkeys;
        UpdateGlobalHotkeyVisuals();
        SetSidebarCollapsed(_settings.IsSidebarCollapsed, animate: false);
        InitLyricsVisualizerBars();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;
        DesktopClickThroughSwitch.IsChecked = _settings.DesktopLyricsClickThrough;
        UpdateDesktopLyricsToggleVisual();

        UpdateQualityBadgeTexts();
        FpsLimitLabel.ToolTip = FormatFpsStatusText(_settings.TargetFps);
        ApplyAmbientFrameRate(_settings.TargetFps);
        // 首次启动且用户未手动改过玻璃强度时，检测远程桌面或低端显卡 (< Tier 2) 自动降级为 Off，其余默认 Standard
        if (!_settings.GlassQualityUserCustomized)
        {
            bool lowCap = SystemParameters.IsRemoteSession || ((RenderCapability.Tier >> 16) < 2);
            _settings.GlassIntensity = lowCap ? "Off" : "Standard";
        }
        else if (string.Equals(_settings.GlassIntensity, "Strong", StringComparison.OrdinalIgnoreCase))
        {
            _settings.GlassIntensity = "High";
        }

        ApplyPaletteToVisuals(_lastCoverPalette);
        ApplyLyricsBackgroundStyleVisuals();
        UpdateLyricsBgStyleVisuals();
        UpdateGlassIntensityVisuals();
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();

        // 恢复上次记忆的音量与静音状态（静音时滑块视觉归零，取消静音立即还原记忆音量）
        double savedVol = Math.Clamp(_settings.Volume, 0.0, 1.0);
        double visualVol = _settings.IsMuted ? 0.0 : savedVol;
        _syncingVolume = true;
        VolumeSlider.Value = visualVol;
        if (BigVolumeSlider != null) BigVolumeSlider.Value = visualVol;
        _player.Volume = savedVol;
        _player.IsMuted = _settings.IsMuted;
        UpdateMuteGlyph();
        _syncingVolume = false;

        _initializingSettings = false;
    }

    private int _monitorRefreshHz = AppSettingsService.GetMonitorRefreshRate();
    private IntPtr _currentMonitorHandle;

    private void RefreshCurrentMonitorHz(bool force = false)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            // 同屏拖动时直接指针比对短路返回（< 1 微秒，零内存分配、零驱动查询）
            IntPtr hMon = AppSettingsService.GetMonitorHandleForWindow(hwnd);
            if (!force && hMon != IntPtr.Zero && hMon == _currentMonitorHandle)
                return;

            _currentMonitorHandle = hMon;
            int hz = AppSettingsService.GetMonitorRefreshRateForHandle(hMon);
            if (hz != _monitorRefreshHz || force)
            {
                _monitorRefreshHz = hz;
                if (FpsLimitLabel != null)
                    FpsLimitLabel.ToolTip = FormatFpsStatusText(_settings.TargetFps);
                if (_settings.TargetFps <= 0)
                    ApplyAmbientFrameRate(_settings.TargetFps);
            }
        }
        catch { }
    }

    private int EffectiveAnimationFps => _settings.TargetFps switch
    {
        30 => 30,
        60 => 60,
        120 => 120,
        _ => _monitorRefreshHz
    };

    private string FormatFpsStatusText(int fps) => fps switch
    {
        30 => "当前刷新率：30 Hz（极致省电）",
        60 => "当前刷新率：60 Hz（标准均衡）",
        120 => "当前刷新率：120 Hz（高刷流畅）",
        _ => $"当前刷新率：垂直同步（{_monitorRefreshHz} Hz）"
    };

    private void ApplyAmbientFrameRate(int fps)
    {
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            int eff = fps switch { 30 => 20, 60 => 30, 120 => 45, _ => Math.Clamp(_monitorRefreshHz / 2, 30, 60) };
            Timeline.SetDesiredFrameRate(sb, eff);
        }
    }

    private void ApplyAntiBandingDither()
    {
        // 128x128 monochrome noise tile (~64KB RAM) eliminates 8-bit dark gradient banding / ripples
        const int size = 128;
        var bmp = new System.Windows.Media.Imaging.WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        var pixels = new byte[size * size * 4];
        var rng = new Random(2026);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            byte v = (byte)rng.Next(0, 256);
            pixels[i] = v;
            pixels[i + 1] = v;
            pixels[i + 2] = v;
            pixels[i + 3] = 255;
        }
        bmp.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bmp.Freeze();

        var tile = new ImageBrush(bmp)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, size, size),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        tile.Freeze();

        ShellDitherLayer.Background = tile;
        LyricsDitherLayer.Background = tile;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshCurrentMonitorHz(force: true);
        RestoreLastPlaybackState();
        UpdateTopBarCompactLayout();
        _ = CheckForUpdatesOnStartupAsync();

        try
        {
            RefreshLocalPlaylists();
            LoadMusicFolders();
            LoadRecentTracksFromDisk();
            await LoadDiscoverAsync();
            await RefreshBilibiliProfileAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"启动加载失败：{ex.Message}");
        }
    }


    /// <summary>
    /// 并发导航时，旧请求的 finally 不能关掉新请求刚打开的遮罩，所以用代际号配对。
    /// 悬浮玻璃药丸平滑淡入/微缩放/下浮，并按需启停旋转弧线动画（隐藏后零开销）。
    /// </summary>
    private int BeginLoading(string? message = null)
    {
        int gen = ++_loadingGeneration;
        LoadingOverlayText.Text = string.IsNullOrWhiteSpace(message) ? "正在加载..." : message;

        bool alreadyVisible = LoadingOverlay.Visibility == Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Visible;

        var dur = TimeSpan.FromMilliseconds(180);

        if (!alreadyVisible || LoadingOverlay.Opacity < 0.95)
        {
            LoadingOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(LoadingOverlay.Opacity, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingStatusTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingStatusScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingStatusScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
        }

        if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndLoading(int generation)
    {
        if (generation != _loadingGeneration)
            return;

        var dur = TimeSpan.FromMilliseconds(150);

        var fadeOut = new DoubleAnimation(LoadingOverlay.Opacity, 0.0, dur) { EasingFunction = SharedEaseInOutCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (generation == _loadingGeneration)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };

        LoadingOverlay.BeginAnimation(OpacityProperty, fadeOut);
        LoadingStatusTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -6, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingStatusScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingStatusScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
    }

    /// <summary>进入异步加载（搜索/未缓存歌单/专辑）时，隐藏旧列表并展示轻量呼吸骨架屏，避免旧数据闪烁与布局跳动。</summary>
    private void BeginTrackListSkeleton(bool includeArtistStrip = false)
    {
        _skeletonActive = true;
        TracksListBox.BeginAnimation(OpacityProperty, null);
        TracksListBox.Opacity = 0;
        TracksListBox.IsHitTestVisible = false;

        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;

        SearchArtistsSkeleton.Visibility = includeArtistStrip ? Visibility.Visible : Visibility.Collapsed;
        TrackListSkeleton.BeginAnimation(OpacityProperty, null);
        TrackListSkeleton.Visibility = Visibility.Visible;
        TrackListSkeleton.Opacity = 0.65;

        if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
            sb.Begin(this, true);
    }

    /// <summary>加载完成或取消时收起骨架屏，并可选触发列表与艺人卡片的丝滑上浮淡入。</summary>
    private void EndTrackListSkeleton(bool animateReveal = false)
    {
        if (_skeletonActive)
        {
            _skeletonActive = false;
            if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
                sb.Stop(this);
            TrackListSkeleton.BeginAnimation(OpacityProperty, null);
            TrackListSkeleton.Visibility = Visibility.Collapsed;
            SearchArtistsSkeleton.Visibility = Visibility.Collapsed;
        }

        TracksListBox.IsHitTestVisible = true;
        if (animateReveal)
        {
            AnimateTrackListReveal();
        }
        else
        {
            TracksListBox.BeginAnimation(OpacityProperty, null);
            TracksListBox.Opacity = 1.0;
            TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            TracksListTranslate.Y = 0;
        }
    }

    private void AnimateTrackListReveal()
    {
        var dur = TimeSpan.FromMilliseconds(260);

        TracksListBox.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = SharedEaseOutQuart });
        TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14.0, 0.0, dur) { EasingFunction = SharedEaseOutQuart });

        if (SearchArtistsSection.Visibility == Visibility.Visible)
        {
            var artistDur = TimeSpan.FromMilliseconds(240);
            SearchArtistsSection.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, artistDur) { EasingFunction = SharedEaseOutQuart });
            SearchArtistsTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, artistDur) { EasingFunction = SharedEaseOutQuart });
        }
    }

    private void ResetTracksScrollToTop()
    {
        if (FindDescendant<ScrollViewer>(TracksListBox) is ScrollViewer sv)
            sv.ScrollToTop();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    /// <summary>
    /// 内存裁剪（全代 GC + 工作集裁剪）很重，放在 UI 线程会卡住动画和 20Hz 进度 tick。
    /// 改到后台线程执行；_memoryTrimming 防止多次请求排队互相踩踏。
    /// 工作集裁剪只在最小化/需要时做，避免使用中频繁缺页反而变卡。
    /// </summary>
    private void TrimIdleMemory(bool trimWorkingSet = true)
    {
        if (Interlocked.CompareExchange(ref _memoryTrimming, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: true);
                if (trimWorkingSet)
                {
                    using var proc = Process.GetCurrentProcess();
                    SetProcessWorkingSetSize(proc.Handle, -1, -1);
                }
            }
            catch { }
            finally
            {
                Volatile.Write(ref _memoryTrimming, 0);
            }
        });
    }

    private void MarkUserActivity()
    {
        _lastUserInputUtc = DateTime.UtcNow;
        ResumeAmbientMotion();
    }

    private void TryTrimWhenIdle()
    {
        if (WindowState == WindowState.Minimized)
            return;

        var now = DateTime.UtcNow;
        // 前台使用时绝不调用 SetProcessWorkingSetSize 驱逐渲染页（防缺页卡顿）；
        // 闲置 45 秒且物理内存超过 120 MB 时，在后台线程做一次非阻塞 Gen2 + LOH 压缩回收。
        if ((now - _lastUserInputUtc).TotalSeconds < 45)
            return;

        if ((now - _lastIdleTrimUtc).TotalSeconds < 45)
            return;

        _lastIdleTrimUtc = now;
        long workingSet;
        using (var proc = Process.GetCurrentProcess())
            workingSet = proc.WorkingSet64;
        if (workingSet < 120L * 1024 * 1024)
            return;

        TrimIdleMemory(trimWorkingSet: false);
    }


    private void ReleaseHiddenArtistVisuals()
    {
        if (ArtistProfileView.Visibility == Visibility.Visible)
            return;
        if (_artistAlbums.Count == 0 && _artistTopSongs9.Count == 0 && ArtistHeroAvatarBrush.ImageSource == null)
            return;

        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistLatestCover.Source = null;
        ArtistBioBlurBg.Source = null;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
    }


    private async Task LoadUserAvatarAsync(string avatarUrl)
    {
        var avatar = await _imageCache.GetImageAsync(avatarUrl, 96);
        if (avatar != null)
        {
            UserAvatarBrush.ImageSource = avatar;
        }
    }

    #region User Account & Navigation

    private async void UserCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_isSidebarDrawerOpen)
        {
            SetSidebarDrawerOpen(true);
            e.Handled = true;
            return;
        }

        await OpenAccountActionAsync();
    }

    private async void AvatarButton_Click(object sender, RoutedEventArgs e)
    {
        // 收起侧栏时先展开账号卡片。
        if (!_isSidebarDrawerOpen)
        {
            SetSidebarDrawerOpen(true);
            return;
        }

        await OpenAccountActionAsync();
    }

    private void BrandHome_Click(object sender, MouseButtonEventArgs e)
    {
        NavDiscover_Click(this, new RoutedEventArgs());
    }

    private void RailSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarDrawerOpen(true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        });
    }

    private bool _isSidebarCollapsed;
    private int _sidebarAnimGen;
    private bool _isSidebarAnimating;

    private void SidebarCollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed, animate: true);
    }

    private void SidebarLogo_Click(object sender, MouseButtonEventArgs e)
    {
        if (_isSidebarCollapsed)
        {
            SetSidebarCollapsed(false, animate: true);
            return;
        }
        BrandHome_Click(sender, e);
    }

    private void CompactSearchRailBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(false, animate: true);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
        });
    }

    private async void CompactPlaylistItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is PlaylistItem pl)
            await OpenPlaylistAsync(pl);
    }

    private static readonly IEasingFunction SharedEaseOutQuint = CreateFrozenEase(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction SharedDrawerEase = CreateFrozenEase(new PowerEase { Power = 3.6, EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction SharedAppleSpringRail = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.30 });
    private static readonly IEasingFunction SharedAppleSpringDrawer = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 });
    private static readonly IEasingFunction SharedAppleSpringContent = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.14 });
    private static readonly IEasingFunction SharedFastFadeOut = CreateFrozenEase(new QuadraticEase { EasingMode = EasingMode.EaseIn });

    private static T CreateFrozenEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    private void SetSidebarCollapsed(bool collapsed, bool animate)
    {
        _isSidebarCollapsed = collapsed;
        int animGen = ++_sidebarAnimGen;
        if (_settings.IsSidebarCollapsed != collapsed)
        {
            _settings.IsSidebarCollapsed = collapsed;
            if (!_initializingSettings)
                AppSettingsService.Save(_settings);
        }

        if (collapsed) SearchSuggestPopup.IsOpen = false;

        const double WCollapsed = 64.0;
        const double WExpanded = 248.0;
        const double Delta = WExpanded - WCollapsed; // 184px

        // Off 极速模式下侧边栏 0ms 瞬间切换
        if (NormalizedGlassIntensity == "Off")
            animate = false;

        // 彻底移除 TranslateTransform 假位移，使用真实两列 Grid 宽度联动（右边缘全程贴死窗口右侧，绝不外溢弹回）
        if (SidebarDrawerBackdrop != null) SidebarDrawerBackdrop.Visibility = Visibility.Collapsed;
        if (ContentSwitchTranslate != null) { ContentSwitchTranslate.BeginAnimation(TranslateTransform.XProperty, null); ContentSwitchTranslate.X = 0; }
        if (TopPlayerBarTranslate != null) { TopPlayerBarTranslate.BeginAnimation(TranslateTransform.XProperty, null); TopPlayerBarTranslate.X = 0; }
        if (MainContentContainer != null) { MainContentContainer.CacheMode = null; MainContentContainer.Margin = new Thickness(-Delta, 0, 0, 0); }

        if (!animate || SidebarContainer == null || CollapsedRailContainer == null || SidebarLayoutSpacer == null)
        {
            _isSidebarAnimating = false;
            if (SidebarContainer != null)
            {
                SidebarContainer.BeginAnimation(WidthProperty, null);
                SidebarContainer.CacheMode = null;
                SidebarContainer.Width = collapsed ? WCollapsed : WExpanded;
                SidebarContainer.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
                SidebarContainer.Opacity = 1;
            }
            if (SidebarLayoutSpacer != null)
            {
                SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
                SidebarLayoutSpacer.Width = collapsed ? 0.0 : Delta;
            }
            if (SidebarContent != null)
            {
                SidebarContent.BeginAnimation(OpacityProperty, null);
                SidebarContent.Opacity = 1;
                SidebarContent.IsHitTestVisible = !collapsed;
            }
            if (CollapsedRailContainer != null)
            {
                CollapsedRailContainer.BeginAnimation(OpacityProperty, null);
                CollapsedRailContainer.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
                CollapsedRailContainer.Opacity = 1;
            }
            SetLiveVisualBrushActive(NormalizedGlassIntensity == "High");
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
            return;
        }

        int fps = EffectiveAnimationFps;
        var dur = TimeSpan.FromMilliseconds(180);
        var ease = SharedEaseOutCubic;
        _isSidebarAnimating = true;

        // 180ms 真实宽度动画期间暂停全部实时 VisualBrush + BlurEffect 重绘（底层静态模糊快照承接），杜绝掉帧
        SetLiveVisualBrushActive(false);

        SidebarContainer.BeginAnimation(WidthProperty, null);
        SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
        SidebarContent?.BeginAnimation(OpacityProperty, null);
        CollapsedRailContainer.BeginAnimation(OpacityProperty, null);

        // 展开第 1 帧 & 收起全程：立即隐藏窄栏、显示完整侧栏（外层 ClipToBounds + 内部锁定 246px 左对齐，零窄栏边框残留）
        CollapsedRailContainer.Visibility = Visibility.Collapsed;
        SidebarContainer.Visibility = Visibility.Visible;
        SidebarContainer.Opacity = 1;
        SidebarContainer.CacheMode = null;
        if (SidebarContent != null)
        {
            SidebarContent.Opacity = 1;
            SidebarContent.IsHitTestVisible = !collapsed;
        }

        double startSidebarW = collapsed
            ? (SidebarContainer.ActualWidth > 1 ? SidebarContainer.ActualWidth : WExpanded)
            : WCollapsed;
        double targetSidebarW = collapsed ? WCollapsed : WExpanded;
        double startSpacerW = collapsed
            ? (SidebarLayoutSpacer.ActualWidth > 0 ? SidebarLayoutSpacer.ActualWidth : Delta)
            : 0.0;
        double targetSpacerW = collapsed ? 0.0 : Delta;

        SidebarContainer.Width = startSidebarW;
        SidebarLayoutSpacer.Width = startSpacerW;

        var sidebarWidthAnim = new DoubleAnimation(startSidebarW, targetSidebarW, dur) { EasingFunction = ease };
        var spacerWidthAnim = new DoubleAnimation(startSpacerW, targetSpacerW, dur) { EasingFunction = ease };
        Timeline.SetDesiredFrameRate(sidebarWidthAnim, fps);
        Timeline.SetDesiredFrameRate(spacerWidthAnim, fps);

        sidebarWidthAnim.Completed += (_, _) =>
        {
            if (animGen != _sidebarAnimGen) return;
            _isSidebarAnimating = false;
            SidebarContainer.BeginAnimation(WidthProperty, null);
            SidebarContainer.Width = targetSidebarW;
            SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
            SidebarLayoutSpacer.Width = targetSpacerW;

            if (collapsed)
            {
                // 收起动画结束瞬间：原子切回折叠窄栏并隐藏完整侧栏
                CollapsedRailContainer.Opacity = 1;
                CollapsedRailContainer.Visibility = Visibility.Visible;
                SidebarContainer.Visibility = Visibility.Collapsed;
            }
            else
            {
                CollapsedRailContainer.Visibility = Visibility.Collapsed;
                SidebarContainer.Visibility = Visibility.Visible;
            }

            // 动画结束瞬间立即恢复（仅 High 档）实时 VisualBrush 并刷新一次 Viewbox 坐标
            SetLiveVisualBrushActive(NormalizedGlassIntensity == "High");
            UpdateGlassBackdropRects();
        };

        SidebarContainer.BeginAnimation(WidthProperty, sidebarWidthAnim);
        SidebarLayoutSpacer.BeginAnimation(WidthProperty, spacerWidthAnim);
    }

    private void SidebarToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed, animate: true);
    }

    private void UpdateNavIndicators()
    {
        bool home = !_isLyricsViewOpen && _activeViewKey == "discover";
        bool recent = !_isLyricsViewOpen && _activeViewKey == "listening_stats";
        SetNavActive(NavDiscoverBtn, NavDiscoverIndicator, NavDiscoverText, home);
        SetNavActive(CompactDiscoverBtn, CompactDiscoverIndicator, null, home);
        SetNavActive(NavStatsBtn, NavStatsIndicator, NavStatsText, recent);
        foreach (var playlist in _createdPlaylists)
            playlist.IsActive = playlist.Id == _localPlaylistId && _activeViewKey.StartsWith("local_", StringComparison.Ordinal);
        if (!_activeViewKey.StartsWith("local_", StringComparison.Ordinal))
            UserPlaylistsList.SelectedItem = null;
        foreach (var folder in _musicFolders)
            folder.IsActive = _activeViewKey == folder.ViewKey;
        FolderPlaylistsList.SelectedItem = _musicFolders.FirstOrDefault(folder => folder.IsActive);
    }

    private static void SetNavActive(Button? btn, Border? indicator, TextBlock? label, bool active)
    {
        if (indicator != null)
            indicator.BeginAnimation(OpacityProperty, new DoubleAnimation(active ? 1 : 0, TimeSpan.FromMilliseconds(160)));
        if (label != null)
            label.FontWeight = FontWeights.Normal;
        if (btn != null)
        {
            if (active)
                btn.SetResourceReference(Control.BackgroundProperty, "NavigationSelection");
            else
                btn.ClearValue(Control.BackgroundProperty);
        }
    }

    private void SidebarDrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isSidebarCollapsed)
            SetSidebarCollapsed(true, animate: true);
    }

    private void SetSidebarDrawerOpen(bool open)
    {
        // 导航常驻窗口左侧，宽窄切换由 SetSidebarCollapsed 管理。
        _isSidebarDrawerOpen = true;
        if (!open)
            SearchSuggestPopup.IsOpen = false;
    }

    private async void NavDiscover_Click(object sender, RoutedEventArgs e)
    {
        UserPlaylistsList.SelectedItem = null;
        await LoadDiscoverAsync();
    }


    private async void NavStats_Click(object sender, RoutedEventArgs e) => await OpenListeningStatsAsync();

    /// <summary>最近播放：0ms 秒开本地持久化的最近播放记录，复用完整歌曲列表（含搜索、播放全部、红心与动态播放高亮）。</summary>
    private Task OpenListeningStatsAsync()
    {
        ResetSourcePage();
        _localPlaylistId = 0;
        SetSidebarDrawerOpen(false);
        UserPlaylistsList.SelectedItem = null;
        _activeViewKey = "listening_stats";

        var list = _recentTracks.ToList();
        ShowTrackView("最近播放", list.Count > 0 ? "" : "播放任意歌曲后，这里会自动记录你的最近播放");
        ReplaceCurrentTracks(list);
        UpdateNavIndicators();
        return Task.CompletedTask;
    }

    private void LoadRecentTracksFromDisk()
    {
        try
        {
            if (!File.Exists(RecentTracksPath)) return;
            var json = File.ReadAllText(RecentTracksPath);
            var list = System.Text.Json.JsonSerializer.Deserialize<List<TrackItem>>(json);
            if (list != null)
                _recentTracks = list;
        }
        catch { }
    }

    private void RecordRecentTrack(TrackItem track)
    {
        try
        {
            _recentTracks.RemoveAll(t => t.Id == track.Id && t.Source == track.Source);
            _recentTracks.Insert(0, track);
            if (_recentTracks.Count > 100)
                _recentTracks.RemoveRange(100, _recentTracks.Count - 100);

            if (_activeViewKey == "listening_stats")
            {
                ReplaceCurrentTracks(_recentTracks.ToList());
                ViewSubtitleText.Text = "";
            }
            SaveRecentHistory();
        }
        catch { }
    }


    private bool _syncingPlaylistSelection;

    private async void UserPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaylistSelection) return;
        if (UserPlaylistsList.SelectedItem is not PlaylistItem pl)
            return;
        _syncingPlaylistSelection = true;
        try
        {
            FolderPlaylistsList.SelectedItem = null;
            if (FavAlbumsList != null) FavAlbumsList.SelectedItem = null;
        }
        finally { _syncingPlaylistSelection = false; }
        await OpenPlaylistAsync(pl);
    }


    /// <summary>首页通透歌单封面悬停选中特效：平滑微浮 + 1.04x 轻缩放 + 毛玻璃播放按钮与光晕边框淡入（独立实例变换，绝不触发冻结异常）。</summary>
    private void CoverCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: true);
    }

    private void CoverCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: false);
    }

    private static void AnimateCoverCardHover(Panel root, bool hovered)
    {
        if (root.Children.Count == 0 || root.Children[0] is not Grid coverStage)
            return;

        // DataTemplate 内声明的 Transform 会被 WPF 自动 Freeze；在 C# 首次悬停时按需创建可变 TransformGroup，彻底杜绝冻结异常！
        if (coverStage.RenderTransform is not TransformGroup tg || tg.IsFrozen || tg.Children.Count < 2 ||
            tg.Children[0] is not ScaleTransform st || st.IsFrozen ||
            tg.Children[1] is not TranslateTransform tt || tt.IsFrozen)
        {
            st = new ScaleTransform(1.0, 1.0);
            tt = new TranslateTransform(0.0, 0.0);
            tg = new TransformGroup();
            tg.Children.Add(st);
            tg.Children.Add(tt);
            coverStage.RenderTransform = tg;
        }

        var dur = TimeSpan.FromMilliseconds(hovered ? 260 : 220);
        double s = hovered ? 1.04 : 1.0;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(hovered ? -5.0 : 0.0, dur) { EasingFunction = SharedEaseOutQuart });

        if (coverStage.FindName("CoverHoverOverlay") is Border overlay)
        {
            overlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(hovered ? 180 : 160)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private List<AlbumItem> _currentArtistAllAlbums = [];

    private void SearchClearBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchSuggestPopup.IsOpen = false;
        SearchBox.Focus();
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SearchSuggestPopup.IsOpen = false;
            await ExecuteSearchAsync();
        }
        else if (e.Key == Key.Escape)
        {
            SearchSuggestPopup.IsOpen = false;
        }
    }

    private async void SearchBtn_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteSearchAsync();
    }


    private CancellationTokenSource? _loginCts;
    private TaskCompletionSource<bool>? _loginTcs;

    private void FinishLogin(bool ok) => _loginTcs?.TrySetResult(ok);

    private void LoginRefresh_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        _loginCts = new CancellationTokenSource();
        _ = RunLoginLoopAsync(_loginCts.Token);
    }

    private void LoginClose_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        FinishLogin(false);
    }

    /// <summary>点遮罩空白处等于取消登录（误点进来可以立刻退出，不影响当前音源）。</summary>
    private void LoginBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        LoginClose_Click(sender, e);
    }

    /// <summary>点卡片本体不关闭，避免拖动视角时误杀。</summary>
    private void LoginCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void LoginOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            LoginClose_Click(sender, e);
        }
    }

    private async Task ExecuteSearchAsync()
    {
        var kw = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(kw))
            return;

        await ExecuteSearchKeywordAsync(kw);
    }

    private long _heroArtworkRevision;

    private void ShowTrackView(string title, string subtitle, TrackItem? heroTrack = null)
    {
        DiscoverView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        ListeningStatsView.Visibility = Visibility.Collapsed;
        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;
        TrackHeaderPanel.Visibility = Visibility.Visible;
        TrackListView.Visibility = Visibility.Visible;
        HeroActionRow.Visibility = Visibility.Visible;
        PlaylistFilterBorder.Visibility = Visibility.Visible;
        ViewTitleText.Text = title;
        ViewSubtitleText.Text = subtitle;
        bool isSearch = _activeViewKey.StartsWith("search_", StringComparison.Ordinal);
        PlaylistFilterPlaceholder.Text = isSearch ? "筛选当前结果" : "歌单内搜索";
        if (ViewCategoryBadgeText != null)
        {
            ViewCategoryBadgeText.SetResourceReference(StyleProperty, isSearch ? "TrackHeaderCaption" : "TrackHeaderCategory");
            ViewCategoryBadgeText.Text = _activeViewKey.StartsWith("local_", StringComparison.Ordinal) ? "我的歌单" :
                _activeViewKey.StartsWith("folder_", StringComparison.Ordinal) ? "本地歌单" : isSearch ? "搜索结果" : "";
            // Reserve the caption's original height to keep the keyword and source in place.
            ViewCategoryBadgeText.Visibility = isSearch ? Visibility.Hidden :
                ViewCategoryBadgeText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        // 清空过滤框会触发 TextChanged → 140ms 后再整表重建一次，切页时等于白卡一下
        _filterCts?.Cancel();
        _suppressFilterRebuild = true;
        PlaylistFilterBox.Text = string.Empty;
        _suppressFilterRebuild = false;

        SetHeroCover(heroTrack);
        ShowTrackViewResetSkeleton();
        AnimateContentSwitch();
    }

    private void SetHeroCover(TrackItem? heroTrack)
    {
        bool editable = _activeViewKey.StartsWith("local_", StringComparison.Ordinal) ||
                        _activeViewKey.StartsWith("folder_", StringComparison.Ordinal);
        ChooseCoverButton.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        long artworkRevision = ++_heroArtworkRevision;
        HeroCoverImage.Source = null;
        if (heroTrack is { CoverUrl.Length: > 0 })
        {
            HeroCoverImage.Stretch = TaskbarPreviewService.ArtworkStretch(heroTrack.Source);
            HeroCoverBorder.Visibility = Visibility.Visible;
            _ = LoadHeroCoverAsync(heroTrack.CoverUrl, artworkRevision);
        }
        else
        {
            HeroCoverBorder.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowTrackViewResetSkeleton()
    {
        if (_skeletonActive)
            EndTrackListSkeleton(animateReveal: false);
    }

    private void AnimateContentSwitch()
    {
        // 位移 + 轻微淡入：统一使用冻结 QuarticEase，保留切换的丝滑过渡感，且不做 0→1 整屏重绘
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = SharedEaseOutQuart });
        MainContentContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0.76, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart });
    }

    private async Task LoadHeroCoverAsync(string url, long artworkRevision)
    {
        var bmp = await _imageCache.GetImageAsync(url, 220);
        if (bmp != null && artworkRevision == _heroArtworkRevision)
        {
            HeroCoverImage.Source = bmp;
            HeroCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.3, 1.0, TimeSpan.FromMilliseconds(220)));
        }
    }

    private void SyncLikedFlags(IEnumerable<TrackItem> tracks)
    {
        foreach (var track in tracks)
            track.IsLiked = _favorites.Contains((track.ProviderId, track.ItemId));
    }

    private void ReplaceCurrentTracks(List<TrackItem> tracks, bool animateReveal = false)
    {
        SyncLikedFlags(tracks);
        SyncPlayingFlags(tracks);
        _allTracksInView = tracks;
        bool hideAlbum = _detail?.IsBilibili == true ||
            _activeViewKey.StartsWith($"search_{MediaIdentity.Bilibili}_", StringComparison.Ordinal) &&
            tracks.All(track => string.IsNullOrWhiteSpace(track.Album));
        TracksListBox.Tag = hideAlbum;
        TrackListHeaderTitleColumn.Width = new GridLength(hideAlbum ? 68 : 42, GridUnitType.Star);
        TrackListHeaderAlbumColumn.Width = hideAlbum ? new GridLength(0) : new GridLength(23, GridUnitType.Star);
        TrackListHeaderAlbum.Visibility = hideAlbum ? Visibility.Collapsed : Visibility.Visible;
        TrackListHeaderArtist.Text = hideAlbum ? "UP 主" : "歌手";
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        ResetTracksScrollToTop();
        EndTrackListSkeleton(animateReveal: animateReveal);
        // Prefetch first screen's 12 thumbnails in parallel for instant visual pop-in
        foreach (var t in tracks.Take(12))
        {
            if (!string.IsNullOrEmpty(t.ThumbCoverUrl))
                _ = _imageCache.GetImageAsync(t.ThumbCoverUrl, t.Source == MusicSource.Local ? 72 : 64);
        }
    }

    private bool _suppressFilterRebuild;

    private void PlaylistFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var kw = PlaylistFilterBox.Text;
        PlaylistFilterPlaceholder.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Visible : Visibility.Collapsed;
        ClearFilterBtn.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Collapsed : Visibility.Visible;

        if (_suppressFilterRebuild)
            return;

        // 每敲一个字符都 Clear+Add 几百上千行会让输入框明显发涩，这里做 140ms 防抖，
        // 输入过程中只保留最后一次。取消上一次挂起的过滤。
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        var cts = _filterCts = new CancellationTokenSource();
        _ = DebouncedFilterAsync(kw, cts.Token);
    }

    private async Task DebouncedFilterAsync(string kw, CancellationToken ct)
    {
        try
        {
            await Task.Delay(140, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
            return;

        ApplyPlaylistFilter(kw);
        ResetTracksScrollToTop();
    }

    /// <summary>
    /// 过滤框只应该改变“看得见的列表”，不该把播放队列裁成匹配子集，
    /// 否则过滤后再点下一首永远只在几十首子集里循环。
    /// </summary>
    private List<TrackItem> QueueSourceFor(List<TrackItem> visibleFallback)
        => _allTracksInView.Count > 0 ? _allTracksInView : visibleFallback;

    private void ClearFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        PlaylistFilterBox.Text = string.Empty;
        PlaylistFilterBox.Focus();
    }



    private static bool MatchesFilter(TrackItem track, string? keyword) =>
        string.IsNullOrEmpty(keyword) ||
        track.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
        track.Artists.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
        track.Album.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private void ApplyPlaylistFilter(string? keyword)
    {
        var kw = keyword?.Trim();
        // 统一为当前歌单/专辑/云盘/搜索结果按从顶到底 1, 2, 3... 编号（搜歌单内过滤时仍保留原歌单编号）
        for (int i = 0; i < _allTracksInView.Count; i++)
            _allTracksInView[i].Index = i + 1;

        _currentTracks = string.IsNullOrEmpty(kw)
            ? _allTracksInView
            : _allTracksInView.Where(track => MatchesFilter(track, kw)).ToList();
        SetVisibleRows(_currentTracks);
    }

    #endregion

    #region Playback & Lyrics Sync

    private async void TracksListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_batchMode || e.OriginalSource is not DependencyObject origin ||
            ItemsControl.ContainerFromElement(TracksListBox, origin) is not ListBoxItem { DataContext: TrackItem track }) return;
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        _player.SetQueueAndSelect(QueueSourceFor([track]), track);
        await PlayTrackAsync(track);
    }

    private List<TrackItem>? _pendingAddTracks;

    private async void RowPlayNextBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not TrackItem track)
            return;

        bool hadCurrent = _player.InsertNext(track);
        if (!hadCurrent)
        {
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            await PlayTrackAsync(track);
            ShowToast($"已开始播放《{track.Name}》");
            return;
        }

        if (_isQueueOpen)
            RefreshQueueList();
        ShowToast($"已设为下一首播放：《{track.Name}》");
    }

    private async void RowPlayBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            if (!_batchMode) TracksListBox.SelectedItem = track;
            _player.SetQueueAndSelect(QueueSourceFor([track]), track);
            await PlayTrackAsync(track);
        }
    }

    private void UpdateBigLikeVisual(TrackItem? track)
    {
        bool liked = track != null && (_favorites.Contains((track.ProviderId, track.ItemId)) || track.IsLiked);
        var key = liked ? "IconHeartFilledGeometry" : "IconHeartOutlineGeometry";
        var geom = Application.Current.Resources[key] as Geometry;

        if (BigLikeIcon != null)
        {
            if (geom != null) BigLikeIcon.Data = geom;
            BigLikeIcon.Fill = liked ? ThemeBrush("ThemeFavoriteBrush") : BrushLikeIdleWhite;
        }

        if (MiniLikeIcon != null)
        {
            if (geom != null) MiniLikeIcon.Data = geom;
            if (liked)
                MiniLikeIcon.Fill = ThemeBrush("ThemeFavoriteBrush");
            else
                MiniLikeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
        }
    }

    private async void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        // 列表被过滤时从“看得见的第一首”开始，但队列仍是完整列表
        var first = _currentTracks.Count > 0 ? _currentTracks[0] : source[0];
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        _player.SetQueueAndSelect(source, first);
        await PlayTrackAsync(first, automatic: true);
    }

    private async void ShuffleAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        _player.Mode = PlayMode.Shuffle;
        if (Application.Current.Resources["IconShuffleGeometry"] is Geometry geom)
        {
            PlayModeIcon.Data = geom;
            PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
            BigPlayModeIcon.Data = geom;
            BigPlayModeIcon.Fill = ThemeBrush("ThemeTextPrimary");
        }
        var picked = source[Random.Shared.Next(source.Count)];
        _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
        _player.SetQueueAndSelect(source, picked);
        await PlayTrackAsync(picked, automatic: true);
    }

    /// <summary>
    /// url 为空时 error 是给用户看的原因。
    /// </summary>
    // 预取的播放地址：只留一条，命中后立刻作废。切歌时省掉一次网络往返。
    private PrefetchedPlayback? _prefetchedUrl;
    private long _actualQualityTrackId;
    private MusicSource _actualQualitySource;
    private string? _actualTrackQuality;


    // 也会在 BASS 锁/原生回调中执行：只读取原子修订号，不进入 Dispatcher 或 API 会话锁。


    private void OnPlaybackOrderChanged()
    {
        ++_prefetchRevision;
        _prefetchedUrl = null;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchKey = null;
    }

    private void SaveLastQueueIfChanged(long activeTrackId, bool force = false)
    {
        try
        {
            var q = _player.Queue;
            if (q == null || q.Count == 0) return;
            string key = $"{_queueSourceName}|{q.Count}|{q[0].Id}|{q[^1].Id}|{activeTrackId}";
            if (!force && key == _lastSavedQueueKey)
                return;
            _lastSavedQueueKey = key;
            var snapshot = q.ToList();
            string srcName = _queueSourceName;
            _ = Task.Run(() => AppSettingsService.SaveLastQueue(srcName, snapshot, activeTrackId));
        }
        catch { }
    }

    private void SaveLastPlaybackState(bool saveToDisk)
    {
        try
        {
            if (_player.CurrentTrack is TrackItem cur && _pendingResumeTrack == null)
            {
                _settings.LastTrack = SavedTrackSnapshot.FromTrack(cur);
                _settings.LastPositionSeconds = Math.Max(0.0, _player.Position.TotalSeconds);
            }
            else if (_pendingResumeTrack != null)
            {
                _settings.LastTrack = SavedTrackSnapshot.FromTrack(_pendingResumeTrack);
                _settings.LastPositionSeconds = Math.Max(0.0, _pendingResumeSeconds);
            }
            _settings.LastPlayMode = (int)_player.Mode;
            if (saveToDisk)
                AppSettingsService.SaveAsync(_settings);
        }
        catch { }
    }

    private void RestoreLastPlaybackState()
    {
        try
        {
            if (Enum.IsDefined(typeof(PlayMode), _settings.LastPlayMode) && _settings.LastPlayMode != (int)PlayMode.Heartbeat)
            {
                _player.Mode = (PlayMode)_settings.LastPlayMode;
                UpdatePlayModeVisual();
            }

            if (_settings.LastTrack == null || string.IsNullOrWhiteSpace(_settings.LastTrack.Name))
                return;

            var track = _settings.LastTrack.ToTrackItem();
            if (track.ProviderId.Length == 0 || track.ItemId.Length == 0) return;
            double totalSec = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0.0;
            double savedSec = totalSec > 2.0
                ? Math.Clamp(_settings.LastPositionSeconds, 0.0, totalSec - 1.0)
                : Math.Max(0.0, _settings.LastPositionSeconds);

            _pendingResumeTrack = track;
            _pendingResumeSeconds = savedSec;

            // 同时恢复上次播放队列（歌单/专辑/搜索/云盘等），切上一首/下一首和播完连播均无缝衔接
            var (savedQueueSource, savedQueueTracks) = AppSettingsService.LoadLastQueue();
            savedQueueTracks.RemoveAll(saved => saved.ProviderId.Length == 0 || saved.ItemId.Length == 0);
            if (savedQueueTracks.Count > 0)
            {
                var matched = savedQueueTracks.FirstOrDefault(t => t.Id == track.Id && t.Source == track.Source);
                if (matched != null)
                {
                    track = matched;
                    _pendingResumeTrack = track;
                }
                else
                {
                    savedQueueTracks.Insert(0, track);
                }
                _queueSourceName = savedQueueSource;
                _player.SetQueueAndSelect(savedQueueTracks, track);
            }
            else
            {
                _player.SetQueueAndSelect([track], track);
            }
            OnTrackChanged(track);

            // 还原上次精准进度条位置与时间显示（暂停态静默就绪，点击播放或按空格即可从上次位置无缝续播）
            if (totalSec > 0.0)
            {
                _currentProgressRatio = Math.Clamp(savedSec / totalSec, 0.0, 1.0);
                UpdateProgressBarVisuals(_currentProgressRatio);
                string curStr = FormatTime(TimeSpan.FromSeconds(savedSec));
                string totStr = FormatTime(TimeSpan.FromSeconds(totalSec));
                CurrentTimeText.Text = curStr;
                BigCurrentTimeText.Text = curStr;
                TotalTimeText.Text = totStr;
                BigTotalTimeText.Text = totStr;
                _smtc?.UpdatePlaybackState(false);
                _smtc?.UpdateTimeline(TimeSpan.FromSeconds(savedSec), TimeSpan.FromSeconds(totalSec));
            }

            _ = LoadArtworkAndAmbientAsync(track, CancellationToken.None);
            _ = RestoreLastLyricsAsync(track, savedSec);
        }
        catch { }
    }

    private async Task RestoreLastLyricsAsync(TrackItem track, double savedSec)
    {
        try
        {
            await LoadLyricsAsync(track, CancellationToken.None);
            if (_pendingResumeTrack is { } pending && pending.Id == track.Id && pending.Source == track.Source && _lyrics.Count > 0)
                UpdateActiveLyric(TimeSpan.FromSeconds(savedSec));
        }
        catch { }
    }

    private async Task PlayTrackAsync(TrackItem track, double startPositionSeconds = 0, bool automatic = false,
        HashSet<long>? failed = null)
    {
        // 一旦开始播放任意曲目，清除启动恢复待播状态与旧断流重连任务
        _reconnectCts?.Cancel();
        _pendingResumeTrack = null;
        _pendingResumeSeconds = 0;

        ++_prefetchRevision;
        _player.InvalidatePreload(track);
        _qualityChangeCts?.Cancel();
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _playTrackCts = new CancellationTokenSource();
        var cts = _playTrackCts;
        _startingTrackCts = cts;
        var ct = cts.Token;

        try
        {
            // Immediately sync UI text; artwork/lyrics start here so they still run in parallel
            // with the audio-URL request, but they are inside try so nothing escapes to async void.
            OnTrackChanged(track);
            using var metadata = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var artworkTask = LoadArtworkAndAmbientAsync(track, metadata.Token);
            var lyricsTask = LoadLyricsAsync(track, metadata.Token);

            // 若下一首已预打开则直接等 PlayUrl 原子互换（省去同步 Close 阻塞）；否则立刻静音卸载旧曲。
            if (!_player.HasPreloadedTrack(track))
                _player.StopImmediatelyForSwitch();
            var previousAudioFile = _workingAudioFile;

            TimeSpan? startPos = startPositionSeconds > 0.5 ? TimeSpan.FromSeconds(startPositionSeconds) : null;
            bool pendingMatch = track.ProviderId == SongIdentity.Pending;
            string? error = pendingMatch ? "未找到可用音源" : await TryStartAsync(track, cts, startPos);
            ct.ThrowIfCancellationRequested();
            if (error != null && track.Source is MusicSource.Script or MusicSource.Bilibili &&
                NetworkAvailable && PlaybackProvider(track) != null)
                error = await TryStartAsync(track, cts, startPos, refresh: true);
            ct.ThrowIfCancellationRequested();
            if (error != null)
            {
                if (!NetworkAvailable && track.Source != MusicSource.Local)
                {
                    ShowToast("网络已断开，恢复后点击播放继续");
                    return;
                }
                var status = new MatchSearch();
                if (pendingMatch || _settings.RepairFailedTracks)
                {
                    await foreach (var candidate in CandidatesAsync(track, status, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        var originalQueue = _player.Queue.ToArray();
                        if (_player.CurrentTrack is not { } selected || !SongIdentity.Same(selected, track)) return;
                        _player.SetQueueAndSelect(originalQueue.Select(t => SongIdentity.Same(t, track) ? candidate : t)
                            .DistinctBy(t => t.Id), candidate);
                        bool started = false;
                        try
                        {
                            started = await TryStartAsync(candidate, cts, startPos) == null;
                            ct.ThrowIfCancellationRequested();
                        }
                        finally
                        {
                            if (!started && !ct.IsCancellationRequested) _player.SetQueueAndSelect(originalQueue, track);
                        }
                        if (!started) continue;
                        metadata.Cancel();
                        try
                        {
                            ApplyRepair(track, candidate, playing: true);
                            if (!pendingMatch) ShowToast($"《{track.Name}》已换源至{SourceLabel(candidate)}");
                        }
                        catch (Exception ex) { ShowToast($"已换源，保存失败：{ex.Message}"); }
                        track = candidate;
                        artworkTask = LoadArtworkAndAmbientAsync(track, ct);
                        lyricsTask = LoadLyricsAsync(track, ct);
                        error = null;
                        break;
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (error != null)
                {
                    if (!Transient(error) && (!status.Inconclusive || track.Source == MusicSource.Local ||
                        PlaybackProvider(track) == null)) SetIssue(track, "未找到可用音源，点击重新匹配");
                    if (automatic && _settings.SkipFailedTracks)
                    {
                        failed ??= [];
                        failed.Add(track.Id);
                        if (_player.SelectAfterFailure(failed) is { } next)
                        {
                            ShowToast($"《{track.Name}》无法播放，已跳过");
                            await PlayTrackAsync(next, automatic: true, failed: failed);
                            return;
                        }
                        ShowToast(failed.Count >= 3 ? "连续 3 首无法播放，已停止" : "队列中没有其他可播放的歌曲");
                    }
                    else ShowToast($"《{track.Name}》{error}");
                    return;
                }
            }
            RememberHealthy(track);
            if (previousAudioFile != _workingAudioFile) TryDeleteAudio(previousAudioFile);
            ct.ThrowIfCancellationRequested();
            if (ReferenceEquals(_startingTrackCts, cts)) _startingTrackCts = null;
            // 切歌时异步持久化最新曲目与歌单队列（不阻塞 UI 线程）
            RecordRecentTrack(track);
            _settings.LastTrack = SavedTrackSnapshot.FromTrack(track);
            _settings.LastPositionSeconds = startPos?.TotalSeconds ?? 0.0;
            _settings.LastPlayMode = (int)_player.Mode;
            _lastProgressSaveTickMs = Environment.TickCount64;
            AppSettingsService.SaveAsync(_settings);
            SaveLastQueueIfChanged(track.Id);

            // 封面/歌词失败绝不该变成未处理异常
            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch (OutputUnavailableException) { ShowToast("音频设备不可用，请检查系统输出设备"); }
        catch (Exception ex)
        {
            ShowToast($"播放出错：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_startingTrackCts, cts)) _startingTrackCts = null;
        }
    }

    private sealed class OutputUnavailableException : Exception { }

    private async Task<string?> TryStartAsync(TrackItem track, CancellationTokenSource cts,
        TimeSpan? startPos, bool refresh = false)
    {
        var ct = cts.Token;
        try
        {
            if (_bufferedAudio.TryGetValue(CapturePlaybackKey(track), out var cached) && File.Exists(cached.Path))
            {
                if (!await PlayFromBufferAsync(track, cts, ct, startPos))
                {
                    if (!_player.OutputReady) throw new OutputUnavailableException();
                    if (_bufferedAudio.Remove(CapturePlaybackKey(track), out var bad)) TryDeleteAudio(bad.Path);
                    return "缓冲文件不可用";
                }
            }
            else
            {
                var resolved = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track),
                    (key, token) =>
                    {
                        return ResolvePlayUrlAsync(track, key, token, refresh);
                    },
                    async (value, token) =>
                    {
                        bool started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: track.Source == MusicSource.Local,
                            isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token,
                            startPosition: startPos, openStreaming: OpenManagedStream(value, seekable: startPos != null));
                        token.ThrowIfCancellationRequested();
                        if (started || !IsPlaybackCurrent(value.Key)) return value;
                        if (!_player.OutputReady) throw new OutputUnavailableException();
                        if (track.Source == MusicSource.Local)
                            return value with { Url = null, Error = $"无法播放《{track.Name}》，请检查文件格式或文件是否损坏" };
                        // 网络开流失败的本地缓冲也属于同一请求，避免错误事件另起流程覆盖新流。
                        var buffered = await PrepareBufferedPlaybackAsync(track, value, token);
                        token.ThrowIfCancellationRequested();
                        if (!IsPlaybackCurrent(buffered.Key)) return buffered;
                        if (string.IsNullOrEmpty(buffered.Url) || !File.Exists(buffered.Url))
                            return buffered with { Url = null, Error = $"《{track.Name}》缓冲失败，请检查网络" };
                        started = await _player.PlayUrlAsync(track, buffered.Url, isLocalFile: true,
                            isValid: () => IsPlaybackCurrent(buffered.Key), cancellationToken: token, startPosition: startPos);
                        token.ThrowIfCancellationRequested();
                        if (!started)
                        {
                            TryDeleteAudio(buffered.Url);
                            if (!_player.OutputReady) throw new OutputUnavailableException();
                            return buffered with { Url = null, Error = "无法解码音频" };
                        }
                        _bufferedAudio[buffered.Key] = new(buffered.Url, buffered.ActualQuality);
                        TrimBufferedAudio(buffered.Key);
                        return buffered;
                    }, IsPlaybackCurrent, ct);
                if (string.IsNullOrEmpty(resolved.Url)) return resolved.Error ?? "暂无可用播放地址";
                _workingAudioFile = _bufferedAudio.TryGetValue(resolved.Key, out var buffer) ? buffer.Path : null;
                _actualQualityTrackId = track.Id;
                _actualQualitySource = track.Source;
                _actualTrackQuality = resolved.ActualQuality;
                UpdateQualityBadgeTexts();

            }

            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (OutOfMemoryException or OutputUnavailableException))
        {
            return ex is OperationCanceledException or TimeoutException or System.Net.Http.HttpRequestException
                ? "网络请求失败" : ex.Message;
        }
    }

    /// <summary>
    /// 预取只处理紧邻的下一首。正式播放请求统一处理换源及连续失败次数。
    /// </summary>
    private async Task PrefetchUpcomingAsync(TrackItem next)
    {
        int revision = _prefetchRevision;
        var currentTrack = _player.CurrentTrack;
        if (_player.HasPreloadedTrack(next)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var resolved = await ResolvePlayUrlAsync(next, CapturePlaybackKey(next), cts.Token);
            if (string.IsNullOrEmpty(resolved.Url) || cts.IsCancellationRequested || revision != _prefetchRevision ||
                !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key)) return;
            _prefetchedUrl = new(resolved, DateTime.UtcNow);
            _player.PreloadNextUrl(next, resolved.Url, isLocalFile: next.Source == MusicSource.Local,
                isValid: () => IsPlaybackCurrent(resolved.Key), openStreaming: OpenManagedStream(resolved));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private async Task PrefetchNextTrackUrlAsync()
    {
        var currentTrack = _player.CurrentTrack;
        var next = _player.PeekNextTrack();
        if (next == null) return;
        var key = CapturePlaybackKey(next);
        if (_prefetchedUrl is { } cached && cached.Resolution.Key.IsTrack(next) &&
            cached.Resolution.Key.Quality == key.Quality && IsPlaybackCurrent(cached.Resolution.Key) &&
            DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5)) return;
        int revision = _prefetchRevision;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var resolved = await ResolvePlayUrlAsync(next, key, cts.Token);
            if (string.IsNullOrEmpty(resolved.Url) || cts.IsCancellationRequested ||
                revision != _prefetchRevision || !ReferenceEquals(currentTrack, _player.CurrentTrack) ||
                !IsPlaybackCurrent(resolved.Key)) return;
            _prefetchedUrl = new(resolved, DateTime.UtcNow);
            await Task.Delay(600, cts.Token);
            if (!cts.IsCancellationRequested && revision == _prefetchRevision &&
                ReferenceEquals(currentTrack, _player.CurrentTrack) &&
                IsPlaybackCurrent(resolved.Key))
                _player.PreloadNextUrl(next, resolved.Url, isLocalFile: next.Source == MusicSource.Local,
                    isValid: () => IsPlaybackCurrent(resolved.Key), openStreaming: OpenManagedStream(resolved));
        }
        catch { }
    }

    /// <summary>
    /// 真·无缝切歌回调：音频已在 AudioPlayerService 内部零延迟切换并起播，
    /// 这里只负责同步封面、歌词、队列高亮并继续预加载再下一首。
    /// </summary>
    private async Task OnGaplessTrackAdvancedAsync(TrackItem track)
    {
        ++_prefetchRevision;
        RememberHealthy(track);
        RecordRecentTrack(track);
        _qualityChangeCts?.Cancel();
        var resolvedKey = CapturePlaybackKey(track);
        var previousAudioFile = _workingAudioFile;
        _workingAudioFile = _bufferedAudio.TryGetValue(resolvedKey, out var activeBuffer) ? activeBuffer.Path : null;
        if (previousAudioFile != _workingAudioFile) TryDeleteAudio(previousAudioFile);
        TrimBufferedAudio(resolvedKey);
        _actualQualityTrackId = track.Id;
        _actualQualitySource = track.Source;
        _actualTrackQuality = _prefetchedUrl is { } prefetched && prefetched.Resolution.Key.IsTrack(track) &&
            IsPlaybackCurrent(prefetched.Resolution.Key) ? prefetched.Resolution.ActualQuality : null;
        _prefetchedUrl = null;
        UpdateQualityBadgeTexts();
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _playTrackCts = new CancellationTokenSource();
        var ct = _playTrackCts.Token;

        try
        {
            if (_isQueueOpen)
                RefreshQueueList();

            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = LoadLyricsAsync(track, ct);


            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>本地缓冲按来源、曲目、音质及会话修订隔离。</summary>
    private readonly Dictionary<PlaybackCacheKey, BufferedPlayback> _bufferedAudio = [];
    private Task? _audioPrefetchTask;
    private CancellationTokenSource? _audioPrefetchCts;
    private PlaybackCacheKey? _audioPrefetchKey;


    private async Task<bool> PlayFromBufferAsync(TrackItem track, CancellationTokenSource? cts, CancellationToken ct, TimeSpan? startPosition = null)
    {
        bool openFailed = false;
        var prepared = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track),
            (key, token) =>
            {
                openFailed = false;
                return ResolvePlayUrlAsync(track, key, token);
            },
            async (value, token) =>
            {
                var buffered = await PrepareBufferedPlaybackAsync(track, value, token);
                token.ThrowIfCancellationRequested();
                if (!IsPlaybackCurrent(buffered.Key) || string.IsNullOrEmpty(buffered.Url) || !File.Exists(buffered.Url))
                    return buffered;
                bool started = await _player.PlayUrlAsync(track, buffered.Url, isLocalFile: true,
                    isValid: () => IsPlaybackCurrent(buffered.Key), cancellationToken: token, startPosition: startPosition);
                token.ThrowIfCancellationRequested();
                openFailed = !started;
                return started ? buffered : buffered with { Url = null };
            }, IsPlaybackCurrent, ct);
        if (ct.IsCancellationRequested || IsStaleFallback(track, cts) || !IsPlaybackCurrent(prepared.Key)) return false;
        if (string.IsNullOrEmpty(prepared.Url) || !File.Exists(prepared.Url))
        {
            if (!openFailed) ShowToast(prepared.Error ?? $"《{track.Name}》缓冲失败，请检查网络");
            return false;
        }
        _workingAudioFile = prepared.Url;
        _bufferedAudio[prepared.Key] = new(prepared.Url, prepared.ActualQuality);
        TrimBufferedAudio(prepared.Key);
        _actualQualityTrackId = track.Id;
        _actualQualitySource = track.Source;
        _actualTrackQuality = prepared.ActualQuality;
        UpdateQualityBadgeTexts();
        _ = PrefetchNextTrackAudioAsync();

        return true;
    }

    private void TrimBufferedAudio(PlaybackCacheKey keepKey)
    {
        foreach (var key in _bufferedAudio.Keys.ToArray())
        {
            if (key == keepKey || key == _audioPrefetchKey) continue;
            var path = _bufferedAudio[key].Path;
            _bufferedAudio.Remove(key);
            if (path == _workingAudioFile || _bufferedAudio.Values.Any(value => value.Path == path)) continue;
            try { File.Delete(path); } catch { }
        }
    }

    private Task PrefetchNextTrackAudioAsync()
    {
        int revision = _prefetchRevision;
        var currentTrack = _player.CurrentTrack;
        var next = _player.PeekNextTrack();
        if (next == null) return Task.CompletedTask;
        if (next.Source == MusicSource.Local) return PrefetchNextTrackUrlAsync();
        var key = CapturePlaybackKey(next);
        var cached = _bufferedAudio.FirstOrDefault(pair => pair.Key.IsTrack(next) &&
            pair.Key.Quality == key.Quality && IsPlaybackCurrent(pair.Key) && File.Exists(pair.Value.Path));
        if (cached.Value != null)
        {
            _player.PreloadNextUrl(next, cached.Value.Path, isLocalFile: true,
                isValid: () => IsPlaybackCurrent(cached.Key));
            return Task.CompletedTask;
        }
        if (_audioPrefetchKey is { } pendingKey && pendingKey.IsTrack(next) &&
            IsPlaybackCurrent(pendingKey) && _audioPrefetchTask is { IsCompleted: false }) return _audioPrefetchTask;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchCts?.Dispose();
        _audioPrefetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = _audioPrefetchCts.Token;
        _audioPrefetchKey = key;
        return _audioPrefetchTask = DownloadNextAsync();

        async Task DownloadNextAsync()
        {
            try
            {
                await Task.Delay(2500, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(key)) return;
                var resolved = await ResolvePlayUrlAsync(next, key, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key) || string.IsNullOrEmpty(resolved.Url)) return;
                _audioPrefetchKey = resolved.Key;
                var file = await _audioTransport.BufferAsync(resolved.Stream, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key) || string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    TryDeleteAudio(file);
                    return;
                }
                _bufferedAudio[resolved.Key] = new(file, resolved.ActualQuality);
                if (_player.PeekNextTrack() is { } candidate && resolved.Key.IsTrack(candidate))
                    _player.PreloadNextUrl(next, file, isLocalFile: true, isValid: () => IsPlaybackCurrent(resolved.Key));
            }
            catch (OperationCanceledException) { }
            catch { }
        }
    }

    /// <summary>
    /// 判断一次降级播放是否已经过期：用户切歌、或新的播放请求已经取代了它。
    /// 不做过期校验的话，上一首的降级任务会在几十秒后把旧歌重新推回播放器。
    /// </summary>
    private bool IsStaleFallback(TrackItem track, CancellationTokenSource? cts)
    {
        if (!ReferenceEquals(cts, _playTrackCts))
            return true;
        if (cts?.IsCancellationRequested == true)
            return true;
        // CurrentTrack 已经换成别的歌（例如用户点了另一首）→ 本次降级作废
        return _player.CurrentTrack is TrackItem current && (current.Id != track.Id || current.Source != track.Source);
    }

    private CancellationTokenSource? _reconnectCts;
    private int _transportRevision;

    /// <summary>弱网续连使用同一播放请求的准备与原生提交流程，保留断点并校验曲目、音质与会话。</summary>
    private async Task ReconnectCurrentTrackAsync(TrackItem track, TimeSpan resumePos)
    {
        if (track.Source == MusicSource.Local) return;
        var parentCts = _playTrackCts;
        if (parentCts == null || IsStaleFallback(track, parentCts) || !_player.PlayWhenReady)
            return;

        _reconnectCts?.Cancel();
        _reconnectCts?.Dispose();
        using var reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(parentCts.Token);
        _reconnectCts = reconnectCts;
        var ct = reconnectCts.Token;
        int qualityRevision = _qualityRevision;
        int transportRevision = _transportRevision;
        bool IsCurrentRequest() => !ct.IsCancellationRequested && !IsStaleFallback(track, parentCts) &&
            qualityRevision == _qualityRevision && ReferenceEquals(_reconnectCts, reconnectCts);
        bool beganNativeOpen = false;
        void EnsureCurrentRequest()
        {
            if (!IsCurrentRequest() || (!beganNativeOpen && (transportRevision != _transportRevision || !_player.PlayWhenReady)))
                throw new OperationCanceledException(ct);
        }

        int[] backoffMs = [1500, 3000, 5000, 8000, 12000];
        string posText = FormatTime(resumePos);
        ShowToast($"网络波动，正在从 {posText} 自动续连…");
        try
        {
            for (int attempt = 0; attempt < backoffMs.Length; attempt++)
            {
                if (!IsCurrentRequest() || transportRevision != _transportRevision) return;
                await Task.Delay(backoffMs[attempt], ct);
                EnsureCurrentRequest();
                try
                {
                    // 续连重新取链；上一轮缓存和过期直链均不复用。
                    _prefetchedUrl = null;
                    TimeSpan? seekPos = resumePos.TotalSeconds > 0.5 ? resumePos : null;
                    var resolved = await PlaybackPreparation.PrepareAsync(() =>
                        {
                            EnsureCurrentRequest();
                            return CapturePlaybackKey(track);
                        }, ResolveReconnectUrlAsync, async (value, token) =>
                        {
                            EnsureCurrentRequest();
                            if (!IsPlaybackCurrent(value.Key)) return value;
                            beganNativeOpen = true;
                            bool started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: false,
                                isValid: () => IsCurrentRequest() && IsPlaybackCurrent(value.Key),
                                cancellationToken: token, startPosition: seekPos, openStreaming: OpenManagedStream(value, seekable: seekPos != null));
                            token.ThrowIfCancellationRequested();
                            if (started || !IsPlaybackCurrent(value.Key)) return value;
                            EnsureCurrentRequest();
                            var buffered = await PrepareBufferedPlaybackAsync(track, value, token, forceRefresh: true);
                            token.ThrowIfCancellationRequested();
                            EnsureCurrentRequest();
                            if (!IsPlaybackCurrent(buffered.Key)) return buffered;
                            if (string.IsNullOrEmpty(buffered.Url) || !File.Exists(buffered.Url))
                                return buffered with { Url = null };
                            started = await _player.PlayUrlAsync(track, buffered.Url, isLocalFile: true,
                                isValid: () => IsCurrentRequest() && IsPlaybackCurrent(buffered.Key),
                                cancellationToken: token, startPosition: seekPos);
                            token.ThrowIfCancellationRequested();
                            if (!started) return buffered with { Url = null };
                            _workingAudioFile = buffered.Url;
                            _bufferedAudio[buffered.Key] = new(buffered.Url, buffered.ActualQuality);
                            TrimBufferedAudio(buffered.Key);
                            return buffered;
                        }, IsPlaybackCurrent, ct);
                    EnsureCurrentRequest();
                    if (transportRevision != _transportRevision) return;
                    if (string.IsNullOrEmpty(resolved.Url)) continue;
                    _actualQualityTrackId = track.Id;
                    _actualQualitySource = track.Source;
                    _actualTrackQuality = resolved.ActualQuality;
                    UpdateQualityBadgeTexts();
                    if (!_player.IsPlaying) return;

                    double beforeSec = _player.Position.TotalSeconds;
                    await Task.Delay(2600, ct);
                    EnsureCurrentRequest();
                    if (transportRevision != _transportRevision || !_player.IsPlaying) return;
                    double afterSec = _player.Position.TotalSeconds;
                    if (Math.Abs(afterSec - beforeSec) > 0.15 || afterSec > resumePos.TotalSeconds + 0.2)
                    {
                        DiagnosticLogger.Info("AudioPlayer", $"Auto-reconnect succeeded on attempt {attempt + 1} at {posText}: {track.Name}");
                        return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    DiagnosticLogger.Warn("AudioPlayer", $"Auto-reconnect attempt {attempt + 1} failed: {ex.Message}");
                }
            }

            if (IsCurrentRequest() && transportRevision == _transportRevision)
            {
                _pendingResumeTrack = track;
                _pendingResumeSeconds = resumePos.TotalSeconds;
                _player.StopImmediatelyForSwitch();
                double totalSec = Math.Max(track.DurationMs / 1000.0, resumePos.TotalSeconds);
                if (totalSec > 0)
                {
                    _currentProgressRatio = Math.Clamp(resumePos.TotalSeconds / totalSec, 0.0, 1.0);
                    UpdateProgressBarVisuals(_currentProgressRatio);
                    CurrentTimeText.Text = posText;
                    BigCurrentTimeText.Text = posText;
                }
                ShowToast($"网络连接中断，恢复后点击播放即可从 {posText} 继续");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_reconnectCts, reconnectCts)) _reconnectCts = null;
        }

        Task<PlaybackResolution> ResolveReconnectUrlAsync(PlaybackCacheKey key, CancellationToken token)
        {
            EnsureCurrentRequest();
            return ResolvePlayUrlAsync(track, key, token, forceRefresh: true);
        }
    }

    private async Task LoadArtworkAndAmbientAsync(TrackItem track, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        Stretch stretch = TaskbarPreviewService.ArtworkStretch(track.Source);
        var artwork = _imageCache.GetPlaybackArtworkAsync(track, ct);
        if (!artwork.IsCompleted && _imageCache.TryGetCached(track.ThumbCoverUrl, 64) is { } thumb)
        {
            MiniCoverImage.Stretch = stretch;
            MiniCoverImage.Source = thumb;
            _taskbarPreview.SetArtwork(track, thumb);
        }
        var bmp = await artwork;
        if (ct.IsCancellationRequested || bmp == null)
            return;

        // Share the playback artwork across the cover surfaces.
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        MiniCoverImage.Stretch = stretch;
        MiniCoverImage.Source = bmp;
        _taskbarPreview.SetArtwork(track, bmp);
        MiniCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        if (_isLyricsViewOpen && BigCoverImage.Source != null && !ReferenceEquals(BigCoverImage.Source, bmp))
        {
            BigCoverPrevImage.Stretch = BigCoverImage.Stretch;
            BigCoverPrevImage.Source = BigCoverImage.Source;
            var prevFade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease };
            prevFade.Completed += (_, _) =>
            {
                if (ReferenceEquals(BigCoverImage.Source, bmp))
                    BigCoverPrevImage.Source = null;
            };
            BigCoverPrevImage.BeginAnimation(OpacityProperty, prevFade);
            var prevShrink = new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease };
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleXProperty, prevShrink);
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleYProperty, prevShrink);

            SetImmersiveArtwork(bmp, stretch);
            BigCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease });
            var nextZoom = new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = stretch == Stretch.Uniform
                    ? ease : new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 }
            };
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleXProperty, nextZoom);
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleYProperty, nextZoom);
            BigCoverNextTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(14.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        }
        else
        {
            BigCoverPrevImage.Source = null;
            BigCoverPrevImage.Opacity = 0;
            SetImmersiveArtwork(bmp, stretch);
            BigCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        }

        string bgStyle = NormalizedLyricsBgStyle;
        var (palette, softMesh) = await Task.Run(() => (ColorExtractor.Extract(bmp), CreateSoftMeshBitmap(bmp, bgStyle)), ct);
        if (!ct.IsCancellationRequested)
        {
            _lastCoverSourceForGlass = bmp;
            if (softMesh != null)
            {
                _lastSoftMeshBitmap = softMesh;
                ApplyLyricsMeshWithCrossfade(softMesh);
            }
            AnimateAmbientPalette(palette);
            PreloadNextTrackCover();
            _ = PushSmtcThumbnailAsync(bmp, track.Source, ct);
        }
    }

    private async Task PushSmtcThumbnailAsync(System.Windows.Media.Imaging.BitmapSource bmp, MusicSource source, CancellationToken ct)
    {
        if (_smtc == null || ct.IsCancellationRequested) return;
        try
        {
            var bytes = await Task.Run(() =>
            {
                const int target = 200;
                double scale = Math.Min((double)target / bmp.PixelWidth, (double)target / bmp.PixelHeight);
                var scaled = source == MusicSource.Bilibili
                    ? TaskbarPreviewService.RenderArtwork(bmp, null, source, target)
                    : scale < 0.99
                        ? new System.Windows.Media.Imaging.TransformedBitmap(bmp, new ScaleTransform(scale, scale))
                        : bmp;
                var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 84 };
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(scaled));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }, ct);
            if (!ct.IsCancellationRequested)
                await _smtc.UpdateThumbnailAsync(bytes);
        }
        catch { }
    }

    private int _lyricsMeshGeneration;

    /// <summary>切歌时歌词页封面背景“底图常亮 + 顶层单向淡入（350ms）”，100% 不透底且防连点竞态。</summary>
    private void ApplyLyricsMeshWithCrossfade(System.Windows.Media.Imaging.BitmapSource newMesh)
    {
        int gen = Interlocked.Increment(ref _lyricsMeshGeneration);
        if (NormalizedLyricsBgStyle != "CinematicCover")
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = newMesh;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            return;
        }

        var existing = (LyricsMeshImage1.Opacity > 0.5 && LyricsMeshImage1.Source != null)
            ? LyricsMeshImage1.Source
            : (LyricsMeshPrevImage.Source ?? LyricsMeshImage1.Source);
        if (existing != null && !ReferenceEquals(existing, newMesh) && _isLyricsViewOpen)
        {
            // 下层 Prev 始终保持 1.0 不透明垫底，严禁淡出
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = existing;
            LyricsMeshPrevImage.Opacity = 1.0;

            // 上层 Curr(Image1) 单向从 0 -> 1 淡入，完成后固化到 Prev 并重置 Curr 透明度为 0
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = newMesh;

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(350)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _lyricsMeshGeneration)
                    return;
                LyricsMeshPrevImage.Source = newMesh;
                LyricsMeshPrevImage.Opacity = 1.0;
                LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
                LyricsMeshImage1.Opacity = 0.0;
            };
            LyricsMeshImage1.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = newMesh;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = newMesh;
        }
    }

    private void PreloadNextTrackCover()
    {
        var queue = _player.Queue;
        var cur = _player.CurrentTrack;
        if (queue.Count <= 1 || cur == null)
            return;

        int idx = -1;
        for (int i = 0; i < queue.Count; i++)
        {
            if (queue[i].Id == cur.Id && queue[i].Source == cur.Source) { idx = i; break; }
        }
        if (idx >= 0)
        {
            var nextTrack = queue[(idx + 1) % queue.Count];
            if (nextTrack.Source != MusicSource.Local) _ = _imageCache.GetPlaybackArtworkAsync(nextTrack);
        }
    }

    private bool _lyricsReleased;
    private long _lyricLoadRevision;
    private bool _lyricsLoading;

    /// <summary>最小化时丢掉歌词列表（纯文本，恢复窗口时重新解析几乎无感）。</summary>
    private void ReleaseLyricsCache()
    {
        if (_lyrics.Count == 0 && !_lyricsBound)
            return;

        _lyrics = [];
        _lyricsBound = false;
        LyricsItemsControl.ItemsSource = null;
        _lyricsReleased = true;
        _activeLyricIndex = -1;
        NoLyricsPanel.Visibility = Visibility.Collapsed;
        UpdateLyricsTranslationVisual();
        LyricsScrollViewer.ScrollToVerticalOffset(0);
    }

    private void ReloadLyricsIfReleased()
    {
        if (!_lyricsReleased)
            return;

        _lyricsReleased = false;
        if (_player.CurrentTrack is TrackItem track)
            _ = LoadLyricsAsync(track, _playTrackCts?.Token ?? CancellationToken.None);
    }

    private void BindLyricsToVisualTree()
    {
        _lyricsBound = true;
        _activeLyricIndex = -1;
        _currentLyricOffset = 0;
        _targetLyricOffset = 0;
        StopSmoothScroll();
        LyricsScrollViewer.ScrollToVerticalOffset(0);

        if (_lyrics.Count == 0)
        {
            LyricsItemsControl.ItemsSource = null;
            NoLyricsText.Text = _lyricsLoading ? "正在匹配歌词…" : "暂无歌词";
            ChooseLyricsButton.Visibility = _lyricsLoading ? Visibility.Collapsed : Visibility.Visible;
            NoLyricsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            NoLyricsPanel.Visibility = Visibility.Collapsed;
            // 一次性整表绑定，避免逐条 ObservableCollection.Add 触发上百次 UI 树重排
            LyricsItemsControl.ItemsSource = _lyrics;
        }
    }

    private async Task LoadLyricsAsync(TrackItem track, CancellationToken ct)
    {
        long revision = ++_lyricLoadRevision;
        _lyricsLoading = true;
        var pending = FindLyricsAsync(track, ct);
        if (!pending.IsCompleted)
        {
            _lyrics = [];
            _lyricsBound = false;
            if (_isLyricsViewOpen) BindLyricsToVisualTree();
        }
        var lines = await pending;
        if (revision != _lyricLoadRevision) return;
        _lyricsLoading = false;
        if (ct.IsCancellationRequested) return;

        _lyricsReleased = false;
        foreach (var line in lines)
            line.ShowTranslation = _settings.ShowLyricsTranslation;
        _lyrics = lines;
        _lyricsBound = false;
        _activeLyricIndex = -1;
        UpdateLyricsTranslationVisual();

        // 只有在歌词页打开时才立即构建歌词 UI 树；未打开时零开销缓存，彻底消除切歌瞬间卡顿！
        if (_isLyricsViewOpen)
            BindLyricsToVisualTree();

        if (_desktopLyricsWindow?.IsVisible == true)
            SyncDesktopLyricsContent(reloadList: true);
    }

    private void LyricsTranslationBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLyricsTranslation = !_settings.ShowLyricsTranslation;
        AppSettingsService.Save(_settings);

        bool show = _settings.ShowLyricsTranslation;
        foreach (var line in _lyrics)
            line.ShowTranslation = show;

        UpdateLyricsTranslationVisual();
        if (_desktopLyricsWindow?.IsVisible == true)
            SyncDesktopLyricsContent(reloadList: false);

        // 展开/收起译文会改变行高，布局完成后平滑把当前唱到的那一句重新居中
        if (_isLyricsViewOpen && _activeLyricIndex >= 0)
        {
            int idx = _activeLyricIndex;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_isLyricsViewOpen && idx >= 0 && idx < _lyrics.Count)
                    ScrollLyricToCenter(idx);
            });
        }
    }

    private void UpdateLyricsTranslationVisual()
    {
        if (LyricsTranslationBtn == null || LyricsTranslationBtnText == null)
            return;

        bool hasAnyTranslation = _lyrics.Any(l => l.HasTranslation);
        LyricsTranslationBtn.Visibility = hasAnyTranslation ? Visibility.Visible : Visibility.Collapsed;
        if (!hasAnyTranslation)
            return;

        bool show = _settings.ShowLyricsTranslation;
        LyricsTranslationBtnText.Text = "译";
        LyricsTranslationBtn.BorderBrush = show ? ThemeBrush("ThemeTrackFillBrush") : Brushes.Transparent;
        LyricsTranslationBtnText.Foreground = ThemeBrush(show ? "ThemeTextPrimary" : "ThemeIconFill");
        LyricsTranslationBtn.ToolTip = show ? "歌词翻译：已开启（点击切换为仅原文）" : "歌词翻译：已关闭（点击开启译文）";
    }

    private void SyncPlayingFlags(IEnumerable<TrackItem> tracks)
    {
        var current = _player.CurrentTrack;
        foreach (var t in tracks)
            t.IsPlaying = current != null && t.Id == current.Id && t.Source == current.Source;
    }

    private void OnTrackChanged(TrackItem track)
    {
        _taskbarPreview.SetTrack(track);
        if (_lastUiTrack == (track.Source, track.Id))
            return;
        if (ActionPopup.IsOpen && ReferenceEquals(ActionPopup.PlacementTarget, BigQualityBadge))
            ActionPopup.IsOpen = false;
        _lastUiTrack = (track.Source, track.Id);
        SyncPlayingFlags(_allTracksInView);
        MiniTitleText.Text = track.Name;
        MiniArtistPlaceholder.Visibility = Visibility.Collapsed;
        MiniArtistsControl.ItemsSource = track.ArtistList;
        BigTitleText.Text = track.Name;
        BigArtistsControl.ItemsSource = track.ArtistList;

        bool bili = track.Source == MusicSource.Bilibili;
        bool hasAlbum = !string.IsNullOrWhiteSpace(track.Album);
        BigAlbumText.Visibility = hasAlbum || bili ? Visibility.Visible : Visibility.Collapsed;
        BigAlbumText.Text = bili && !hasAlbum ? "查看合集" : track.Album;
        BigAlbumText.ToolTip = bili ? "点击查看合集" : "点击查看专辑详情";
        UpdateBigLikeVisual(track);
        UpdateQualityBadgeTexts();
        LyricsTranslationBtn.Visibility = Visibility.Collapsed;

        Title = $"{track.Name} - {track.Artists} | {AppInfo.Name}";
        _trayIcon?.UpdateTooltip($"{track.Name} - {track.Artists} | {AppInfo.Name}");
        _smtc?.UpdateMetadata(track.Name, track.Artists, track.Album);
        if (track.DurationMs > 0)
            _smtc?.UpdateTimeline(TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
        ClearChorusMarker();


        // Smooth text fade transition on track switch
        var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(260));
        MiniTitleText.BeginAnimation(OpacityProperty, fade);
        BigTitleText.BeginAnimation(OpacityProperty, fade);

        _desktopLyricIndex = -1;
        if (_desktopLyricsWindow?.IsVisible == true)
        {
            _desktopLyricsWindow.SetLyricsList([], track);
            _desktopLyricsWindow.UpdateActiveLine(-1, null);
        }
    }

    private void OnPlayStateChanged(bool isPlaying)
    {
        _taskbarPreview.SetPlaying(isPlaying);
        if (!isPlaying && _pendingResumeTrack == null && _player.CurrentTrack != null)
            SaveLastPlaybackState(saveToDisk: true);

        _smtc?.UpdatePlaybackState(isPlaying);
        if (_player.Duration > TimeSpan.Zero)
            _smtc?.UpdateTimeline(_player.Position, _player.Duration);

        _desktopLyricsWindow?.SetPlayState(isPlaying);
        var iconKey = isPlaying ? "IconPauseGeometry" : "IconPlayGeometry";
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            PlayPauseIcon.Data = geom;
            PlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(1.5, 0, 0, 0);
            BigPlayPauseIcon.Data = geom;
            BigPlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);
        }

        // Apple Music signature artwork spring scale on play/pause (skip hidden animation clock when lyrics view is closed)
        var targetScale = isPlaying ? 1.0 : 0.90;
        if (_isLyricsViewOpen)
        {
            var anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = SharedBackEaseOut
            };
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            if (isPlaying)
                StartCoverRhythm();
        }
        else
        {
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverScale.ScaleX = targetScale;
            BigCoverScale.ScaleY = targetScale;
        }
    }

    private void OnPositionUpdated(TimeSpan pos, TimeSpan dur)
    {
        // 每 5 秒自动静默记录一次当前曲目与精准秒数（最小化/托盘播放期间同样生效，防异常退出丢进度）
        if (_player.IsPlaying && _pendingResumeTrack == null && pos.TotalSeconds >= 1.0)
        {
            long nowMs = Environment.TickCount64;
            if (nowMs - _lastProgressSaveTickMs >= 5000)
            {
                _lastProgressSaveTickMs = nowMs;
                SaveLastPlaybackState(saveToDisk: true);
            }
        }

        if (WindowState == WindowState.Minimized)
        {
            if (_desktopLyricsWindow?.IsVisible == true)
                UpdateDesktopLyricPosition(pos);
            return;
        }

        if (!_isDraggingSlider && dur.TotalSeconds > 0)
        {
            _currentProgressRatio = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0);
            UpdateProgressBarVisuals(_currentProgressRatio);
        }

        // 20Hz tick 里只在“秒”变化时才写 Text：每 50ms 写 4 个 TextBlock 会让排版反复重算。
        var totStr = FormatTime(dur);
        if (totStr != _lastTotalTimeText)
        {
            _lastTotalTimeText = totStr;
            TotalTimeText.Text = totStr;
            BigTotalTimeText.Text = totStr;
        }

        int sec = (int)pos.TotalSeconds;
        if (sec != _lastProgressSecond)
        {
            _lastProgressSecond = sec;
            var curStr = FormatTime(pos);
            CurrentTimeText.Text = curStr;
            if (_isLyricsViewOpen)
                BigCurrentTimeText.Text = curStr;
        }

        if (_isLyricsViewOpen)
        {
            UpdateActiveLyric(pos);
        }

        if (_desktopLyricsWindow?.IsVisible == true)
        {
            UpdateDesktopLyricPosition(pos);
        }
    }

    private void UpdateProgressBarVisuals(double ratio)
    {
        // 用 RenderTransform 缩放代替每帧改 Width：改 Width 会触发父级重新测量/排布，
        // ScaleX 只影响渲染，且歌词页关闭时跳过隐藏大进度条写入，降低 20Hz 前台开销。
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        if (MiniProgressScale != null) MiniProgressScale.ScaleX = ratio;
        if (_isLyricsViewOpen && BigProgressScale != null) BigProgressScale.ScaleX = ratio;
    }

    private (MusicSource Source, long Id)? _currentChorusTrack;
    private long _currentChorusStartMs;
    private double _currentChorusRatio = -1;

    private void ClearChorusMarker()
    {
        _currentChorusTrack = null;
        _currentChorusStartMs = 0;
        _currentChorusRatio = -1;
        if (MiniChorusMarker != null) MiniChorusMarker.Visibility = Visibility.Collapsed;
        if (BigChorusMarker != null) BigChorusMarker.Visibility = Visibility.Collapsed;
    }


    private void UpdateChorusMarkerPositions()
    {
        if (_currentChorusRatio < 0)
            return;
        if (MiniProgressTrack != null && MiniChorusTranslate != null && MiniProgressTrack.ActualWidth > 0)
            MiniChorusTranslate.X = Math.Clamp(MiniProgressTrack.ActualWidth * _currentChorusRatio - 3.0, 0, Math.Max(0, MiniProgressTrack.ActualWidth - 6.0));
        if (BigProgressTrack != null && BigChorusTranslate != null && BigProgressTrack.ActualWidth > 0)
            BigChorusTranslate.X = Math.Clamp(BigProgressTrack.ActualWidth * _currentChorusRatio - 4.5, 0, Math.Max(0, BigProgressTrack.ActualWidth - 9.0));
    }

    private void ChorusMarker_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentChorusStartMs <= 0 || _player.CurrentTrack is not TrackItem track ||
            _currentChorusTrack != (track.Source, track.Id))
            return;
        e.Handled = true;
        var target = TimeSpan.FromMilliseconds(_currentChorusStartMs);
        SeekCurrentTrack(target);
        if (_currentChorusRatio >= 0)
        {
            _currentProgressRatio = _currentChorusRatio;
            UpdateProgressBarVisuals(_currentProgressRatio);
        }
        ShowToast($"已跳转至副歌 {FormatTime(target)}");
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateProgressBarVisuals(_currentProgressRatio);
        UpdateChorusMarkerPositions();
    }

    private void UpdateActiveLyric(TimeSpan pos)
    {
        if (_lyrics.Count == 0)
            return;

        int newIndex = -1;
        for (int i = 0; i < _lyrics.Count; i++)
        {
            if (_lyrics[i].Time <= pos + TimeSpan.FromMilliseconds(120))
                newIndex = i;
            else
                break;
        }

        if (newIndex == _activeLyricIndex)
            return;

        int oldIndex = _activeLyricIndex;
        _activeLyricIndex = newIndex;

        // 全曲所有非当前行保持一致的 3 档离散模糊（0 / 1.8 / 4.2），配合每行独立 BitmapCache：
        // 往下手动滚动再多行也不会突然变实，且每次切句因 PropertyChanged 判重仍仅有 4 行重算模糊，零卡顿！
        bool useBlur = _settings.EnableLyricBlur && !_settings.UltraLowMemoryMode;
        for (int i = 0; i < _lyrics.Count; i++)
        {
            int dist = newIndex < 0 ? 99 : Math.Abs(i - newIndex);
            _lyrics[i].IsActive = (i == newIndex);
            _lyrics[i].IsPast = (i < newIndex);

            _lyrics[i].BlurRadius = !useBlur ? 0.0 : dist switch
            {
                0 => 0.0,
                1 => 1.5,
                _ => 3.2
            };

            _lyrics[i].LineOpacity = dist switch
            {
                0 => 1.0,
                1 => 0.52,
                2 => 0.34,
                3 => 0.24,
                _ => 0.18
            };
        }

        if (_isLyricsViewOpen && newIndex >= 0 && DateTime.UtcNow >= _manualScrollUntil)
        {
            ScrollLyricToCenter(newIndex);
        }
    }

    private void ScrollLyricToCenter(int index)
    {
        if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container)
            return;

        try
        {
            // 先把可能进行中的 GPU 位移合并回当前视觉位置，保证快速连续切句/快节奏说唱也零跳动
            double currentVisualY = LyricsScrollTranslate?.Y ?? 0.0;
            double prevOffset = LyricsScrollViewer.VerticalOffset;

            var transform = container.TransformToAncestor(LyricsScrollViewer);
            var point = transform.Transform(new Point(0, 0));
            // point.Y 已包含 currentVisualY，减去 currentVisualY 得到真实布局坐标
            double desiredOffset = prevOffset + (point.Y - currentVisualY)
                                   - (LyricsScrollViewer.ViewportHeight * 0.46)
                                   + (container.ActualHeight / 2.0);
            double targetOffset = Math.Clamp(desiredOffset, 0, LyricsScrollViewer.ScrollableHeight);
            double delta = targetOffset - prevOffset;

            if (Math.Abs(delta) < 0.5 && Math.Abs(currentVisualY) < 0.5)
                return;

            // 核心黑科技：一次性提交最终 VerticalOffset（仅 1 次布局），同时反向设 TranslateTransform.Y 抵消视觉位移，
            // 再交给 WPF 硬件合成线程做纯 GPU DoubleAnimation（460ms 滚动全程 0 次布局、0 次 UI 线程回调、锁死原生高刷！）
            LyricsScrollViewer.ScrollToVerticalOffset(targetOffset);
            _currentLyricOffset = targetOffset;
            _targetLyricOffset = targetOffset;

            if (LyricsScrollTranslate != null)
            {
                // 从顶部跨几十行回跳到当前句时，将视觉滑入距离限制在 ±260px 内，避免整首 50 行同时高速扫过屏幕拖垮渲染线程
                double startY = Math.Clamp(delta + currentVisualY, -260.0, 260.0);
                // 460ms 歌词滑动期间暂缓每帧律动/海浪/背景重绘，把 GPU 合成线程 100% 让给歌词滚动
                _lyricScrollAnimUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.48);
                LyricsScrollTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                LyricsScrollTranslate.Y = startY;
                var slide = new DoubleAnimation(startY, 0.0, TimeSpan.FromMilliseconds(460))
                {
                    EasingFunction = SharedEaseOutCubic
                };
                Timeline.SetDesiredFrameRate(slide, EffectiveAnimationFps);
                LyricsScrollTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
            }
        }
        catch { }
    }

    private void StartSmoothScroll()
    {
        // 已升级为纯 GPU 合成线程 TranslateTransform 动画，不再挂 CompositionTarget.Rendering 每帧触发 ScrollViewer 布局
    }

    private void StopSmoothScroll()
    {
        if (_isRenderHooked)
        {
            _isRenderHooked = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }
        if (LyricsScrollTranslate != null)
        {
            double visualY = LyricsScrollTranslate.Y;
            LyricsScrollTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            LyricsScrollTranslate.Y = 0.0;
            if (Math.Abs(visualY) > 0.5 && LyricsScrollViewer != null)
            {
                double aligned = Math.Clamp(LyricsScrollViewer.VerticalOffset - visualY, 0, LyricsScrollViewer.ScrollableHeight);
                LyricsScrollViewer.ScrollToVerticalOffset(aligned);
            }
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        StopSmoothScroll();
    }

    private void LyricsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        StopSmoothScroll();
        _manualScrollUntil = DateTime.UtcNow.AddSeconds(3.5);
    }

    private void LyricLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is LyricLine line)
        {
            _manualScrollUntil = DateTime.MinValue;
            SeekCurrentTrack(line.Time);
        }
    }

    #endregion

    #region Immersive Lyrics View & Ambient Animations

    private int _openLyricsAnimGen;

    private void OpenLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (_isLyricsViewOpen) return;
        _isLyricsViewOpen = true;
        int animGen = ++_openLyricsAnimGen;
        UpdateNavIndicators();

        // 先完成歌词绑定与状态同步，避免在 280ms 进场动画期间触发布局与重绘
        if (!_lyricsBound)
            BindLyricsToVisualTree();
        UpdateActiveLyric(_player.Position);

        BigCurrentTimeText.Text = CurrentTimeText.Text;
        if (BigProgressScale != null) BigProgressScale.ScaleX = _currentProgressRatio;
        BigCoverContainer.CacheMode = new BitmapCache { RenderAtScale = 1.25 };

        // 进场过渡期间暂缓动态背景/频谱海浪/封面律动，整层挂 0.75x GPU 纹理滑入淡入（4K/2K 显存拷贝减半，落定瞬间切回 1:1 原生锐利）
        PauseAmbientMotion();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = Visibility.Collapsed;
        ImmersiveLyricsLayer.CacheMode = new BitmapCache { RenderAtScale = 0.75 };
        ImmersiveLyricsLayer.Opacity = 0;
        ImmersiveLyricsLayer.Visibility = Visibility.Visible;

        int openFps = EffectiveAnimationFps;
        var openFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutCubic };
        Timeline.SetDesiredFrameRate(openFade, openFps);
        var openSlide = new DoubleAnimation(36, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = SharedEaseOutExpo };
        Timeline.SetDesiredFrameRate(openSlide, openFps);
        openSlide.Completed += (_, _) =>
        {
            if (!_isLyricsViewOpen || animGen != _openLyricsAnimGen) return;
            ImmersiveLyricsLayer.CacheMode = null;
            BigCoverContainer.CacheMode = null;
            if (!_isInLowPowerBackground)
                MainShellGrid.Visibility = Visibility.Hidden;

            UpdateChorusMarkerPositions();
            if (_activeLyricIndex >= 0)
                ScrollLyricToCenter(_activeLyricIndex);

            if (LyricsVisualizerHost != null)
                LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;

            if (_settings.EnableAmbientMotion && !_settings.UltraLowMemoryMode && Resources["AmbientGlowStoryboard"] is Storyboard sb)
            {
                sb.Begin(this, true);
                _ambientPaused = false;
            }
            StartCoverRhythm();
        };

        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, openFade);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, openSlide);

        SetImmersiveIdleState(false);
        SetImmersiveCursorHidden(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private bool _isCoverFocusMode;

    private bool ShouldAutoHideImmersiveControlsNow =>
        _settings.AutoHideImmersiveControls &&
        (_isCoverFocusMode ? _settings.AutoHideOnCoverFocusPage : _settings.AutoHideOnLyricsPage);

    private void SyncImmersiveAutoHideTimer()
    {
        if (!_isLyricsViewOpen) return;
        if (!ShouldAutoHideImmersiveControlsNow)
            SetImmersiveIdleState(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void BigCover_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_isLyricsViewOpen)
            return;
        SetCoverFocusMode(!_isCoverFocusMode, animate: true);
        SyncImmersiveAutoHideTimer();
    }

    private int _coverFocusAnimGen;
    private long _coverFocusAnimUntilTicks;
    private long _lyricScrollAnimUntilTicks;

    /// <summary>纯享封面模式：过渡期间将全屏 7 层流光背景压成 1 张 0.5x GPU 纹理、右侧歌词免重排单纹理淡入淡出，彻底消除全屏来回切换掉帧。</summary>
    private void SetCoverFocusMode(bool enabled, bool animate)
    {
        _isCoverFocusMode = enabled;
        int animGen = ++_coverFocusAnimGen;
        double targetX = enabled ? ImmersiveContentGrid.ActualWidth * 0.27 : 0.0;
        double targetScale = enabled ? 1.18 : 1.0;
        double targetCtrlY = enabled ? 32.0 : 0.0;

        ImmersiveRightLyricsColumn.IsHitTestVisible = !enabled;
        LyricsTranslationBtn.IsHitTestVisible = !enabled;

        if (!animate)
        {
            _coverFocusAnimUntilTicks = 0;
            ImmersiveBackdropHost.CacheMode = null;
            ImmersiveRightLyricsColumn.CacheMode = null;
            ImmersiveControlsPanel.CacheMode = null;
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = targetX;
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverFocusScale.ScaleX = targetScale;
            BigCoverFocusScale.ScaleY = targetScale;
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverAuraFocusScale.ScaleX = targetScale;
            BigCoverAuraFocusScale.ScaleY = targetScale;
            ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ImmersiveControlsTranslate.Y = targetCtrlY;
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, null);
            ImmersiveRightLyricsColumn.Opacity = enabled ? 0.0 : 1.0;
            ImmersiveRightLyricsColumn.Visibility = Visibility.Visible;
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLyricsTranslate.X = enabled ? 28.0 : 0.0;
            LyricsTranslationBtn.BeginAnimation(OpacityProperty, null);
            LyricsTranslationBtn.Opacity = enabled ? 0.0 : 1.0;
            return;
        }

        int fps = EffectiveAnimationFps;
        int durMs = enabled ? 420 : 400;
        var dur = TimeSpan.FromMilliseconds(durMs);

        // 过渡期间暂缓背景漂移 + 律动，并仅在此 400ms 内把背景临时压为 1 张 0.5x GPU 纹理（动画结束立即摘掉避免动态重绘抖动）
        _coverFocusAnimUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * ((durMs + 40) / 1000.0));
        PauseAmbientMotion();
        ImmersiveBackdropHost.CacheMode = new BitmapCache { RenderAtScale = 0.5 };
        ImmersiveControlsPanel.CacheMode = new BitmapCache { EnableClearType = true };
        ImmersiveRightLyricsColumn.Visibility = Visibility.Visible;
        ImmersiveRightLyricsColumn.CacheMode = new BitmapCache();

        DoubleAnimation MakeAnim(double to, TimeSpan d, IEasingFunction ease, TimeSpan? begin = null)
        {
            var a = new DoubleAnimation(to, d) { EasingFunction = ease };
            if (begin.HasValue) a.BeginTime = begin.Value;
            Timeline.SetDesiredFrameRate(a, fps);
            return a;
        }

        var moveX = MakeAnim(targetX, dur, SharedEaseOutExpo);
        moveX.Completed += (_, _) =>
        {
            if (animGen == _coverFocusAnimGen)
            {
                ImmersiveBackdropHost.CacheMode = null;
                ImmersiveControlsPanel.CacheMode = null;
                ImmersiveRightLyricsColumn.CacheMode = null;
                ResumeAmbientMotion();
            }
        };
        ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, moveX);
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, MakeAnim(targetCtrlY, dur, SharedEaseOutExpo));

        if (enabled)
        {
            var hideDur = TimeSpan.FromMilliseconds(150);
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, MakeAnim(0.0, hideDur, SharedEaseOutCubic));
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, MakeAnim(24.0, hideDur, SharedEaseOutCubic));
            LyricsTranslationBtn.BeginAnimation(OpacityProperty, MakeAnim(0.0, TimeSpan.FromMilliseconds(120), SharedEaseOutCubic));
        }
        else
        {
            var showDur = TimeSpan.FromMilliseconds(260);
            var delay = TimeSpan.FromMilliseconds(80);
            var showFade = new DoubleAnimation(0.0, 1.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            Timeline.SetDesiredFrameRate(showFade, fps);
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, showFade);
            var showSlide = new DoubleAnimation(24.0, 0.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            Timeline.SetDesiredFrameRate(showSlide, fps);
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, showSlide);
            LyricsTranslationBtn.BeginAnimation(OpacityProperty, MakeAnim(1.0, TimeSpan.FromMilliseconds(200), SharedEaseOutCubic, delay));
        }
    }

    private void CloseLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        _isLyricsViewOpen = false;
        if (!_isInLowPowerBackground)
            MainShellGrid.Visibility = Visibility.Visible;
        if (_isCoverFocusMode)
            SetCoverFocusMode(false, animate: false);
        UpdateNavIndicators();
        StopSmoothScroll();
        StopCoverRhythm();
        _idleHideTimer.Stop();
        SetImmersiveIdleState(false);
        SetImmersiveCursorHidden(false);

        // 收起时掉帧的主因：整层透明度动画会让每一帧都对「多行模糊歌词 + 环境光」重新合成。
        // 只在这 200ms 里挂一张位图缓存（退场期间内容是静止的），合成从"逐行重算模糊"降成一次位图混合，
        // 动画结束立刻摘掉，不会长期占那张全窗纹理。
        if (Resources["AmbientGlowStoryboard"] is Storyboard stopSb)
            stopSb.Stop(this);
        ImmersiveLyricsLayer.CacheMode = new BitmapCache();

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseInCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isLyricsViewOpen)
            {
                ImmersiveLyricsLayer.CacheMode = null;
                BigCoverContainer.CacheMode = null;
                BigCoverPrevImage.Source = null;
                ImmersiveLyricsLayer.Visibility = Visibility.Collapsed;
                // 歌词页收起后卸载隐藏的歌词行可视化容器（保留纯文本 _lyrics，再打开 <2ms 瞬时重建）
                if (_lyricsBound)
                {
                    LyricsItemsControl.ItemsSource = null;
                    _lyricsBound = false;
                }
            }
        };
        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, fadeOut);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 48, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseInCubic });
    }

    private void AnimateAmbientPalette(AmbientPalette p)
    {
        _lastCoverPalette = p;
        ApplyPaletteToVisuals(p);
    }

    private void ApplyPaletteToVisuals(AmbientPalette p)
    {
        var dur = TimeSpan.FromMilliseconds(460);
        // 流光沉浸只从封面更新背景和光晕，控件使用全局中性色。
        AmbientBaseBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(p.DeepBase, dur));
        Blob1Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(205, p.Primary.R, p.Primary.G, p.Primary.B), dur));
        Blob2Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(185, p.Secondary.R, p.Secondary.G, p.Secondary.B), dur));
        Blob3Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(170, p.Accent.R, p.Accent.G, p.Accent.B), dur));
        Blob4Color.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(155, p.Accent.R, p.Primary.G, p.Secondary.B), dur));
        BigCoverAuraColor1.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(215, p.Primary.R, p.Primary.G, p.Primary.B), dur));
        BigCoverAuraColor2.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromArgb(115, p.Accent.R, p.Accent.G, p.Accent.B), dur));

        var shellTop = Color.FromRgb(
            (byte)Math.Clamp(p.Primary.R * 0.36 + 10, 12, 72),
            (byte)Math.Clamp(p.Primary.G * 0.36 + 10, 12, 72),
            (byte)Math.Clamp(p.Primary.B * 0.36 + 12, 12, 78));
        var shellMid = Color.FromRgb(
            (byte)Math.Clamp(p.Secondary.R * 0.22 + 8, 10, 44),
            (byte)Math.Clamp(p.Secondary.G * 0.22 + 8, 10, 44),
            (byte)Math.Clamp(p.Secondary.B * 0.22 + 10, 10, 48));
        ShellAmbientStart.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(shellTop, dur));
        ShellAmbientMid.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(shellMid, dur));
        ShellAmbientEnd.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Color.FromRgb(14, 14, 16), dur));

        ApplyGlassMaterialStyling();
        _ = RefreshLiquidGlassSnapshotsAsync();
        UpdateFadePresetVisuals();
        UpdateLyricsBgStyleVisuals();
        UpdateGlassIntensityVisuals();
        UpdateFpsPresetVisuals();
    }

    #endregion

    #region Transport, Sliders & Window Controls

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        ++_transportRevision;
        if (_pendingResumeTrack != null)
        {
            var resumeTrack = _pendingResumeTrack;
            double resumeSec = _pendingResumeSeconds;
            _pendingResumeTrack = null;
            _pendingResumeSeconds = 0;
            _ = PlayTrackAsync(resumeTrack, resumeSec);
            return;
        }
        _player.TogglePlayPause();
    }

    private async void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = _player.GetNextTrack(manual: true);
        if (next != null) await PlayTrackAsync(next);
    }

    private async void PrevBtn_Click(object sender, RoutedEventArgs e)
    {
        var prev = _player.GetPreviousTrack();
        if (prev != null) await PlayTrackAsync(prev);
    }

    private void UpdatePlayModeVisual()
    {
        var (iconKey, tip) = _player.Mode switch
        {
            PlayMode.SingleLoop => ("IconRepeatOneGeometry", "单曲循环"),
            PlayMode.Shuffle => ("IconShuffleGeometry", "随机播放"),
            PlayMode.Heartbeat => ("IconHeartbeatGeometry", "心动模式"),
            _ => ("IconRepeatGeometry", "顺序播放")
        };
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            PlayModeIcon.Data = geom;
            BigPlayModeIcon.Data = geom;
            if (_player.Mode == PlayMode.Heartbeat)
            {
                PlayModeIcon.Fill = ThemeBrush("ThemeAccentBrush");
                BigPlayModeIcon.Fill = ThemeBrush("ThemeAccentBrush");
            }
            else
            {
                PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
                BigPlayModeIcon.Fill = ThemeBrush("ThemeTextPrimary");
            }
        }
        PlayModeBtn.ToolTip = tip;
        BigPlayModeBtn.ToolTip = tip;
    }

    private void PlayModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _player.CyclePlayMode();
        UpdatePlayModeVisual();
        SaveLastPlaybackState(saveToDisk: true);
    }

    private bool _hasDraggedTrack;
    private double _pressStartX;

    private void ProgressTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement track || track.ActualWidth <= 0)
            return;

        _isDraggingSlider = true;
        _hasDraggedTrack = false;
        _pressStartX = e.GetPosition(track).X;
        track.CaptureMouse();
        double ratio = Math.Clamp(_pressStartX / track.ActualWidth, 0.0, 1.0);
        ApplyProgressRatio(ratio, seekNow: true);
        e.Handled = true;
    }

    private int _miniChorusHoverState; // 0=rest, 1=onTrack, 2=nearMarker
    private int _bigChorusHoverState;

    private void SetChorusMarkerHoverState(bool isBig, int state)
    {
        if (isBig)
        {
            if (_bigChorusHoverState == state || BigChorusMarker == null || BigChorusScale == null) return;
            _bigChorusHoverState = state;
            AnimateChorusMarker(BigChorusMarker, BigChorusScale, state);
        }
        else
        {
            if (_miniChorusHoverState == state || MiniChorusMarker == null || MiniChorusScale == null) return;
            _miniChorusHoverState = state;
            AnimateChorusMarker(MiniChorusMarker, MiniChorusScale, state);
        }
    }

    private static void AnimateChorusMarker(Border marker, ScaleTransform scale, int state)
    {
        double targetOpacity = state switch { 2 => 1.0, 1 => 0.56, _ => 0.34 };
        double targetScale = state switch { 2 => 1.28, 1 => 0.80, _ => 0.58 };
        var dur = TimeSpan.FromMilliseconds(140);
        marker.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, dur) { EasingFunction = SharedEaseOutCubic });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutCubic });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutCubic });
    }

    private void ProgressTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement track)
            return;

        double x = e.GetPosition(track).X;

        if (_currentChorusRatio >= 0 && track.ActualWidth > 0)
        {
            bool isBig = ReferenceEquals(track, BigProgressTrack);
            double markerCenterX = track.ActualWidth * _currentChorusRatio;
            double dist = Math.Abs(x - markerCenterX);
            SetChorusMarkerHoverState(isBig, dist <= 28.0 ? 2 : 1);
        }

        if (!_isDraggingSlider || e.LeftButton != MouseButtonState.Pressed)
            return;

        if (Math.Abs(x - _pressStartX) > 2)
            _hasDraggedTrack = true;

        double ratio = Math.Clamp(x / Math.Max(1, track.ActualWidth), 0.0, 1.0);
        ApplyProgressRatio(ratio, seekNow: false);
    }

    private void ProgressTrack_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement track)
            SetChorusMarkerHoverState(ReferenceEquals(track, BigProgressTrack), 0);
    }

    private void ProgressTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSlider || sender is not FrameworkElement track)
            return;

        if (_hasDraggedTrack)
        {
            double ratio = Math.Clamp(e.GetPosition(track).X / Math.Max(1, track.ActualWidth), 0.0, 1.0);
            ApplyProgressRatio(ratio, seekNow: true);
        }
        _isDraggingSlider = false;
        if (track.IsMouseCaptured)
            track.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void ProgressTrack_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _isDraggingSlider = false;
    }

    private void ApplyProgressRatio(double ratio, bool seekNow)
    {
        _currentProgressRatio = Math.Clamp(ratio, 0.0, 1.0);
        UpdateProgressBarVisuals(_currentProgressRatio);

        if (_pendingResumeTrack != null && _pendingResumeTrack.DurationMs > 0)
        {
            double targetSec = (_pendingResumeTrack.DurationMs / 1000.0) * _currentProgressRatio;
            var formatted = FormatTime(TimeSpan.FromSeconds(targetSec));
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                var resumeTrack = _pendingResumeTrack;
                _pendingResumeTrack = null;
                _pendingResumeSeconds = 0;
                _manualScrollUntil = DateTime.MinValue;
                _ = PlayTrackAsync(resumeTrack, targetSec);
            }
            return;
        }

        if (_player.Duration.TotalSeconds > 0)
        {
            var target = TimeSpan.FromSeconds(_player.Duration.TotalSeconds * _currentProgressRatio);
            var formatted = FormatTime(target);
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                _manualScrollUntil = DateTime.MinValue;
                SeekCurrentTrack(target);
                _smtc?.UpdateTimeline(target, _player.Duration);
            }
        }
    }

    private void SeekCurrentTrack(TimeSpan position)
    {
        _streamSeekCts?.Cancel();
        bool reconnecting = _reconnectCts != null;
        if (reconnecting)
        {
            ++_transportRevision;
            _reconnectCts?.Cancel();
        }
        else if (_startingTrackCts == null && _qualityChangeCts == null &&
                 _player.CurrentTrack is { Source: MusicSource.Bilibili } biliTrack && _player.HasLoadedNetworkTrack(biliTrack))
        {
            _ = SeekNetworkAudioAsync(biliTrack, position);
            return;
        }
        bool seeked = _player.Seek(position);
        if (reconnecting && _player.PlayWhenReady && _player.CurrentTrack is TrackItem track)
            _ = ReconnectCurrentTrackAsync(track, _player.GetResumePosition(track) ?? position);
        else if (!seeked && _startingTrackCts == null && _qualityChangeCts == null && _player.CurrentTrack is { } streamingTrack &&
                 _player.HasLoadedNetworkTrack(streamingTrack))
            _ = SeekNetworkAudioAsync(streamingTrack, position);
    }

    private bool _syncingVolume;
    private bool _isHoveringMiniVolume;
    private bool _isHoveringBigVolume;
    private DispatcherTimer? _volumeSaveTimer;
    private DispatcherTimer? _volumeBadgeHideTimer;

    private void UpdateVolumeBadgeContentAndPosition()
    {
        double ratio = _player.IsMuted ? 0.0 : Math.Clamp(_player.Volume, 0.0, 1.0);
        int pct = (int)Math.Round(ratio * 100.0);
        string text = pct.ToString();

        if (MiniVolumeBadge != null)
        {
            MiniVolumeBadge.Text = text;
            double w = VolumeSlider != null && VolumeSlider.ActualWidth > 0 ? VolumeSlider.ActualWidth : 68.0;
            const double thumbR = 5.5;
            double thumbCenter = thumbR + ratio * Math.Max(0, w - thumbR * 2);
            if (MiniVolumeBadgeTranslate != null)
                MiniVolumeBadgeTranslate.X = thumbCenter - (MiniVolumeBadge.Width * 0.5);
        }

        if (BigVolumeBadge != null)
        {
            BigVolumeBadge.Text = text;
            double w = BigVolumeSlider != null && BigVolumeSlider.ActualWidth > 0 ? BigVolumeSlider.ActualWidth : 300.0;
            const double thumbR = 6.0;
            double thumbCenter = thumbR + ratio * Math.Max(0, w - thumbR * 2);
            if (BigVolumeBadgeTranslate != null)
                BigVolumeBadgeTranslate.X = thumbCenter - (BigVolumeBadge.Width * 0.5);
        }
    }

    private void VolumeArea_MouseEnter(object sender, MouseEventArgs e)
    {
        bool isBig = ReferenceEquals(sender, BigVolumeArea);
        if (isBig) _isHoveringBigVolume = true;
        else _isHoveringMiniVolume = true;

        _volumeBadgeHideTimer?.Stop();
        UpdateVolumeBadgeContentAndPosition();

        var fadeIn = new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(110)) { EasingFunction = SharedEaseOutCubic };
        if (isBig) BigVolumeBadge?.BeginAnimation(OpacityProperty, fadeIn);
        else MiniVolumeBadge?.BeginAnimation(OpacityProperty, fadeIn);
    }

    private void VolumeArea_MouseLeave(object sender, MouseEventArgs e)
    {
        bool isBig = ReferenceEquals(sender, BigVolumeArea);
        if (isBig) _isHoveringBigVolume = false;
        else _isHoveringMiniVolume = false;

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic };
        if (isBig) BigVolumeBadge?.BeginAnimation(OpacityProperty, fadeOut);
        else MiniVolumeBadge?.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void ShowTransientVolumeBadge()
    {
        if (_initializingSettings) return;
        UpdateVolumeBadgeContentAndPosition();

        var fadeIn = new DoubleAnimation(0.92, TimeSpan.FromMilliseconds(90)) { EasingFunction = SharedEaseOutCubic };
        if (_isHoveringMiniVolume || !_isLyricsViewOpen)
            MiniVolumeBadge?.BeginAnimation(OpacityProperty, fadeIn);
        if (_isLyricsViewOpen)
            BigVolumeBadge?.BeginAnimation(OpacityProperty, fadeIn);

        if (_isHoveringMiniVolume || _isHoveringBigVolume)
        {
            _volumeBadgeHideTimer?.Stop();
            return;
        }

        if (_volumeBadgeHideTimer == null)
        {
            _volumeBadgeHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _volumeBadgeHideTimer.Tick += (_, _) =>
            {
                _volumeBadgeHideTimer.Stop();
                var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = SharedEaseOutCubic };
                if (!_isHoveringMiniVolume)
                    MiniVolumeBadge?.BeginAnimation(OpacityProperty, fadeOut);
                if (!_isHoveringBigVolume)
                    BigVolumeBadge?.BeginAnimation(OpacityProperty, fadeOut);
            };
        }
        _volumeBadgeHideTimer.Stop();
        _volumeBadgeHideTimer.Start();
    }

    private void ScheduleSaveVolume()
    {
        if (_initializingSettings) return;
        _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
        _settings.IsMuted = _player.IsMuted;
        if (_volumeSaveTimer == null)
        {
            _volumeSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _volumeSaveTimer.Tick += (_, _) =>
            {
                _volumeSaveTimer.Stop();
                AppSettingsService.Save(_settings);
            };
        }
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        _syncingVolume = true;
        if (_player.IsMuted && e.NewValue > 0.005)
            _player.IsMuted = false;
        _player.Volume = e.NewValue;
        if (BigVolumeSlider != null) BigVolumeSlider.Value = e.NewValue;
        UpdateMuteGlyph();
        _syncingVolume = false;
        ShowTransientVolumeBadge();
        ScheduleSaveVolume();
    }

    private void BigVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        _syncingVolume = true;
        if (_player.IsMuted && e.NewValue > 0.005)
            _player.IsMuted = false;
        _player.Volume = e.NewValue;
        if (VolumeSlider != null) VolumeSlider.Value = e.NewValue;
        UpdateMuteGlyph();
        _syncingVolume = false;
        ShowTransientVolumeBadge();
        ScheduleSaveVolume();
    }

    private void VolumeArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int delta = e.Delta > 0 ? 2 : -2;
        if (_player.IsMuted && delta > 0)
            _player.IsMuted = false;

        int curPct = (int)Math.Round(Math.Clamp(VolumeSlider.Value, 0.0, 1.0) * 100.0);
        int nextPct = Math.Clamp(curPct + delta, 0, 100);
        double next = nextPct / 100.0;

        _syncingVolume = true;
        VolumeSlider.Value = next;
        if (BigVolumeSlider != null) BigVolumeSlider.Value = next;
        _player.Volume = next;
        UpdateMuteGlyph();
        _syncingVolume = false;
        ShowTransientVolumeBadge();
        ScheduleSaveVolume();
        e.Handled = true;
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _player.IsMuted = !_player.IsMuted;
        double visualVol = _player.IsMuted ? 0.0 : Math.Clamp(_player.Volume, 0.0, 1.0);
        _syncingVolume = true;
        VolumeSlider.Value = visualVol;
        if (BigVolumeSlider != null) BigVolumeSlider.Value = visualVol;
        _syncingVolume = false;

        UpdateMuteGlyph();
        ShowTransientVolumeBadge();

        // 点静音立即落盘（不等 600ms 防抖）
        _volumeSaveTimer?.Stop();
        _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
        _settings.IsMuted = _player.IsMuted;
        AppSettingsService.Save(_settings);
    }

    private void UpdateMuteGlyph()
    {
        if (MuteIcon == null) return;
        var key = (_player.IsMuted || _player.Volume <= 0.01) ? "IconMuteGeometry" : "IconVolumeGeometry";
        if (Application.Current.Resources[key] is Geometry geom)
            MuteIcon.Data = geom;
    }

    // 侧栏抽屉盖在内容上时，点窗口按钮（最小化/最大化/关闭）应当先把抽屉收掉，
// 否则最小化回来会看到抽屉还开着、内容仍是旧的。
    private void CollapseSidebarBeforeWindowAction()
    {
        if (_isSidebarDrawerOpen)
            SetSidebarDrawerOpen(false);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        WindowState = WindowState.Minimized;
    }

    private bool _isPseudoMaximized;
    private Rect _pseudoRestoreBounds = new(120, 80, 1160, 740);

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        SetPseudoMaximized(!_isPseudoMaximized);
    }

    /// <summary>
    /// 使用无边框工作区铺满（保持 WindowState.Normal + GlassFrameThickness=0）替代系统 WindowState.Maximized：
    /// 彻底绕开 Windows 11 + 高刷/VRR/双屏下 WPF WindowChrome 最大化触发的 DWM D3D9 掉帧 Bug，
    /// 让全屏与窗口模式保持 100% 相同的原生满帧流畅度！
    /// </summary>
    private void SetPseudoMaximized(bool maximize)
    {
        if (_isPseudoMaximized == maximize)
            return;

        if (maximize)
        {
            if (WindowState == WindowState.Normal && Width > 200 && Height > 200)
                _pseudoRestoreBounds = new Rect(Left, Top, Width, Height);

            _isPseudoMaximized = true;
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var dpi = VisualTreeHelper.GetDpi(this);
            if (AppSettingsService.TryGetMonitorWorkAreaPixels(hwnd, out int pxL, out int pxT, out int pxW, out int pxH))
            {
                Left = pxL / dpi.DpiScaleX;
                Top = pxT / dpi.DpiScaleY;
                Width = pxW / dpi.DpiScaleX;
                Height = pxH / dpi.DpiScaleY;
            }
            else
            {
                var wa = SystemParameters.WorkArea;
                Left = wa.Left;
                Top = wa.Top;
                Width = wa.Width;
                Height = wa.Height;
            }
        }
        else
        {
            _isPseudoMaximized = false;

            Left = _pseudoRestoreBounds.Left;
            Top = _pseudoRestoreBounds.Top;
            Width = _pseudoRestoreBounds.Width;
            Height = _pseudoRestoreBounds.Height;
        }

        UpdateMaximizeIcons();
        MainShellGrid.Margin = new Thickness(0);
        UpdateGlassBackdropRects();
    }

    private void UpdateMaximizeIcons()
    {
        bool isMax = _isPseudoMaximized || WindowState == WindowState.Maximized;
        var maxGeom = Geometry.Parse(isMax
            ? "M 2,4.2 L 7.8,4.2 L 7.8,10 L 2,10 Z M 4.2,4.2 L 4.2,2 L 10,2 L 10,7.8 L 7.8,7.8"
            : "M 2,2.8 A 1,1 0 0 1 3,1.8 L 9,1.8 A 1,1 0 0 1 10,2.8 L 10,9.2 A 1,1 0 0 1 9,10.2 L 3,10.2 A 1,1 0 0 1 2,9.2 Z");
        maxGeom.Freeze();
        if (MaxBtnIcon != null) MaxBtnIcon.Data = maxGeom;
        if (LyricsMaxBtnIcon != null) LyricsMaxBtnIcon.Data = maxGeom;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        HideToTray();
    }

    private void HideToTray()
    {
        SaveLastPlaybackState(saveToDisk: true);
        if (_isReallyExiting)
            return;
        _isHiddenToTray = true;
        _trayIcon?.Show();
        Hide();
        UpdateLowPowerBackgroundState();
    }

    internal void RestoreFromTray()
    {
        _isHiddenToTray = false;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        UpdateLowPowerBackgroundState();
    }

    private void ExitFromTray()
    {
        _isReallyExiting = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _globalHotkeys?.Dispose();
        _globalHotkeys = null;
        _smtc?.Dispose();
        _smtc = null;
        Close();
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_showInstanceMsg != 0 && (uint)msg == _showInstanceMsg)
        {
            Dispatcher.BeginInvoke(RestoreFromTray);
            handled = true;
            return IntPtr.Zero;
        }
        if (_trayIcon?.ProcessMessage(msg, lParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (_globalHotkeys?.ProcessMessage(msg, wParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }

        const int WM_SETCURSOR = 0x0020;
        const int WM_SYSCOMMAND = 0x0112;
        const int SC_MAXIMIZE = 0xF030;
        const int SC_RESTORE = 0xF120;
        const int WM_ENTERSIZEMOVE = 0x0231;
        const int WM_EXITSIZEMOVE = 0x0232;

        if (msg == WM_SETCURSOR && _isImmersiveCursorHidden && _isLyricsViewOpen)
        {
            // 与 PotPlayer / VLC 看视频同款 Win32 底层隐藏指针，覆盖标题栏与所有子控件，静止不闪烁
            SetCursor(IntPtr.Zero);
            handled = true;
            return new IntPtr(1);
        }

        if (msg == WM_SYSCOMMAND)
        {
            long cmd = wParam.ToInt64() & 0xFFF0;
            if (cmd == SC_MAXIMIZE)
            {
                Dispatcher.BeginInvoke(() => SetPseudoMaximized(!_isPseudoMaximized));
                handled = true;
                return IntPtr.Zero;
            }
            if (cmd == SC_RESTORE && _isPseudoMaximized && WindowState != WindowState.Minimized)
            {
                Dispatcher.BeginInvoke(() => SetPseudoMaximized(false));
                handled = true;
                return IntPtr.Zero;
            }
        }

        if (msg == WM_ENTERSIZEMOVE)
        {
            // 若在铺满状态下开始手动拖边缘/拖标题栏，自动退出铺满标记以便随时自由调整大小
            if (_isPseudoMaximized)
            {
                _isPseudoMaximized = false;
                UpdateMaximizeIcons();
            }
            // Pause GPU ambient animations while dragging/resizing so window drag stays buttery smooth
            StopSmoothScroll();
            PauseAmbientMotion();
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            ResumeAmbientMotion();
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 环境光 Storyboard 的暂停/恢复必须成对，以前是“无条件 Pause、有条件 Resume”，
    /// 拖动几次之后动画就再也不动了。
    /// </summary>
    private void PauseAmbientMotion()
    {
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
            sb.Pause(this);
        _ambientPaused = true;
    }

    private void ResumeAmbientMotion()
    {
        if (!_ambientPaused)
            return;

        _ambientPaused = false;
        if (_isLyricsViewOpen && _settings.EnableAmbientMotion && !_settings.UltraLowMemoryMode &&
            Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            sb.Resume(this);
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        // 拦截标题栏双击 / Aero 拖顶触发的系统 Maximized，自动转成无掉帧的 WorkArea 伪最大化
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            SetPseudoMaximized(true);
            return;
        }

        UpdateMaximizeIcons();
        MainShellGrid.Margin = new Thickness(0);
        UpdateLowPowerBackgroundState();
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        if (_isOccludedByFullscreenApp)
        {
            _isOccludedByFullscreenApp = false;
            UpdateLowPowerBackgroundState();
        }
    }

    /// <summary>检测前台是否有游戏（独占 D3D/无边框全屏）或浏览器（如 Chrome F11/全屏视频）覆盖了本窗口所在显示器。</summary>
    private void CheckFullscreenOcclusion()
    {
        if (WindowState == WindowState.Minimized || !IsLoaded)
            return;

        bool occluded = DetectOtherAppFullscreen();
        if (occluded != _isOccludedByFullscreenApp)
        {
            _isOccludedByFullscreenApp = occluded;
            UpdateLowPowerBackgroundState();
        }
    }

    private bool DetectOtherAppFullscreen()
    {
        try
        {
            IntPtr myHwnd = new WindowInteropHelper(this).Handle;
            if (myHwnd == IntPtr.Zero)
                return false;

            IntPtr fgHwnd = GetForegroundWindow();
            if (fgHwnd == IntPtr.Zero || fgHwnd == myHwnd)
                return false;

            // 忽略本进程自身的子窗口/弹窗/桌面歌词窗口
            _ = GetWindowThreadProcessId(fgHwnd, out uint fgPid);
            if (fgPid == (uint)Environment.ProcessId)
                return false;

            // 忽略桌面与任务栏窗口
            int clsLen = GetClassName(fgHwnd, _fgClassBuf, _fgClassBuf.Length);
            if (clsLen > 0)
            {
                var cls = _fgClassBuf.AsSpan(0, clsLen);
                if (cls.SequenceEqual("Progman") || cls.SequenceEqual("WorkerW") || cls.SequenceEqual("Shell_TrayWnd"))
                    return false;
            }

            // 1. 系统原生通知状态：3 = 独占 D3D 全屏游戏，2 = 全屏应用/浏览器 F11/无边框全屏，4 = 演示模式
            int quns = 0;
            bool hasQuns = SHQueryUserNotificationState(out quns) == 0;
            if (hasQuns && quns == 3) // QUNS_RUNNING_D3D_FULL_SCREEN
                return true;

            // 2. 判断前景窗口是否和本播放器在同一个显示器上（双屏用户把播放器放副屏时绝不误伤）
            const uint MONITOR_DEFAULTTONEAREST = 2;
            IntPtr myMon = MonitorFromWindow(myHwnd, MONITOR_DEFAULTTONEAREST);
            IntPtr fgMon = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
            if (myMon != fgMon)
                return false;

            // 2a. 全屏状态（Chrome F11 / 视频全屏 / 无边框全屏游戏）或同屏最大化窗口（如最大化 Chrome 成为焦点）
            if ((hasQuns && (quns == 2 || quns == 4)) || IsZoomed(fgHwnd))
                return true;

            // 3. 几何判定：前景窗口铺满工作区/整屏，或完全盖住播放器窗口区域
            if (GetWindowRect(fgHwnd, out RECT fgRect))
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(myMon, ref mi))
                {
                    int workW = mi.rcWork.Right - mi.rcWork.Left;
                    int workH = mi.rcWork.Bottom - mi.rcWork.Top;
                    int fgW = fgRect.Right - fgRect.Left;
                    int fgH = fgRect.Bottom - fgRect.Top;
                    if (workW > 0 && workH > 0 && fgW >= workW - 16 && fgH >= workH - 16)
                        return true;
                }

                if (GetWindowRect(myHwnd, out RECT myRect) &&
                    fgRect.Left <= myRect.Left + 8 &&
                    fgRect.Top <= myRect.Top + 8 &&
                    fgRect.Right >= myRect.Right - 8 &&
                    fgRect.Bottom >= myRect.Bottom - 8)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void UpdateLowPowerBackgroundState()
    {
        bool shouldSleep = WindowState == WindowState.Minimized || _isHiddenToTray || _isOccludedByFullscreenApp;
        if (shouldSleep == _isInLowPowerBackground)
            return;

        _isInLowPowerBackground = shouldSleep;
        bool showDesktopLyrics = IsDesktopLyricsEnabled;

        // 统一游戏/全屏/最小化后台低功耗模式：挂起 50ms UI tick、停止全部渲染与动效、释放闲置内存，音频无缝继续播放
        _player.SetBackgroundMode(shouldSleep, keepLyricTicks: shouldSleep && showDesktopLyrics);

        if (shouldSleep)
        {
            StopSmoothScroll();
            StopCoverRhythm();
            PauseAmbientMotion();
            _idleTrimTimer.Stop();

            // 隐藏底层主壳体，彻底阻断隐藏态下 VisualBrush + BlurEffect + 均衡器重绘（CPU 压至 ~0.1%-0.3%）
            MainShellGrid.Visibility = Visibility.Hidden;

            ReleaseHiddenArtistVisuals();
            _imageCache.ClearLargePool();
            _lastSoftMeshBitmap = null;
            ReleaseLiquidGlassSnapshots();
            BigCoverPrevImage.Source = null;
            BigCoverImage.Source = null;
            LyricsMeshPrevImage.Source = null;
            LyricsMeshImage1.Source = null;
            LyricsMeshImage2.Source = null;
            if (!showDesktopLyrics)
                ReleaseLyricsCache();
            else if (WindowState == WindowState.Minimized || _isHiddenToTray)
                ShowDesktopLyricsWindow();

            _memoryTrimTimer.Interval = TimeSpan.FromSeconds(15);
            TrimIdleMemory(trimWorkingSet: true);
        }
        else
        {
            MainShellGrid.Visibility = _isLyricsViewOpen ? Visibility.Hidden : Visibility.Visible;
            if (showDesktopLyrics && _desktopLyricsWindow?.IsVisible == true)
                _desktopLyricsWindow.EnsureTopmostNoActivate();
            _idleTrimTimer.Start();
            _memoryTrimTimer.Interval = TimeSpan.FromSeconds(45);
            UpdateFullscreenProportions();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
            _ = RefreshLiquidGlassSnapshotsAsync();
            ResumeAmbientMotion();
            if (_isLyricsViewOpen)
                StartCoverRhythm();
            ReloadLyricsIfReleased();
            if (_player.CurrentTrack is TrackItem currentTrack && BigCoverImage.Source == null)
                _ = LoadArtworkAndAmbientAsync(currentTrack, _playTrackCts?.Token ?? CancellationToken.None);
        }
    }

    private bool IsDesktopLyricsEnabled => _settings.DesktopLyricsOnMinimize == true;

    private void DesktopLyricsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLyricsEnabled(_desktopLyricsWindow?.IsVisible != true, showToast: true);
    }

    private void SetDesktopLyricsEnabled(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsOnMinimize = enabled;
        AppSettingsService.Save(_settings);

        if (enabled)
        {
            ShowDesktopLyricsWindow();
            if (WindowState == WindowState.Minimized)
                _player.SetBackgroundMode(true, keepLyricTicks: true);
        }
        else
        {
            HideDesktopLyricsWindow();
            if (WindowState == WindowState.Minimized)
                _player.SetBackgroundMode(true, keepLyricTicks: false);
        }

        UpdateDesktopLyricsToggleVisual();
        if (showToast)
        {
            ShowToast(enabled
                ? "已开启桌面歌词"
                : "已关闭桌面歌词");
        }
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
        bool on = _desktopLyricsWindow?.IsVisible == true;
        DesktopLyricsToggleBtn.ToolTip = on ? "关闭桌面歌词" : "开启桌面歌词";
        System.Windows.Automation.AutomationProperties.SetName(DesktopLyricsToggleBtn, (string)DesktopLyricsToggleBtn.ToolTip);
        DesktopLyricsToggleBtn.BorderBrush = on ? ThemeBrush("ThemeTrackFillBrush") : Brushes.Transparent;
        DesktopLyricsToggleBtn.Foreground = ThemeBrush(on ? "ThemeTextPrimary" : "ThemeIconFill");
    }

    private void ShowDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
        {
            _desktopLyricsWindow.EnsureTopmostNoActivate();
            return;
        }

        if (_desktopLyricsWindow == null)
        {
            _desktopLyricsWindow = new DesktopLyricsWindow();
            _desktopLyricsWindow.PrevRequested += () => PrevBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.PlayPauseRequested += () => PlayPauseBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.NextRequested += () => NextBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.TranslateToggleRequested += () => LyricsTranslationBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.ClickThroughRequested += () => SetDesktopLyricsClickThrough(true);
            _desktopLyricsWindow.RestoreMainRequested += () =>
            {
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Activate();
                _desktopLyricsWindow?.EnsureTopmostNoActivate();
            };
            _desktopLyricsWindow.HideRequested += () =>
            {
                SetDesktopLyricsEnabled(false, showToast: false);
            };
            _desktopLyricsWindow.ConfigChanged += cfg =>
            {
                _settings.DesktopLyricsStyle = cfg.Style;
                _settings.DesktopLyricsFontSize = cfg.ClassicFontSize;
                _settings.DesktopLyricsImmersiveFontSize = cfg.ImmersiveFontSize;
                _settings.DesktopLyricsOpacity = cfg.Opacity;
                _settings.DesktopLyricsWidth = cfg.ClassicWidth;
                _settings.DesktopLyricsHeight = cfg.ClassicHeight;
                _settings.DesktopLyricsImmersiveWidth = cfg.ImmersiveWidth;
                _settings.DesktopLyricsImmersiveHeight = cfg.ImmersiveHeight;
                _settings.DesktopLyricsLeft = cfg.Left;
                _settings.DesktopLyricsTop = cfg.Top;
                AppSettingsService.Save(_settings);
            };
        }

        _desktopLyricsWindow.ApplySavedConfig(
            _settings.DesktopLyricsStyle,
            _settings.DesktopLyricsFontSize,
            _settings.DesktopLyricsImmersiveFontSize,
            _settings.DesktopLyricsOpacity,
            _settings.DesktopLyricsWidth,
            _settings.DesktopLyricsHeight,
            _settings.DesktopLyricsImmersiveWidth,
            _settings.DesktopLyricsImmersiveHeight,
            _settings.DesktopLyricsLeft,
            _settings.DesktopLyricsTop,
            _settings.ShowLyricsTranslation,
            _settings.DesktopLyricsClickThrough);

        _desktopLyricsWindow.SetPlayState(_player.IsPlaying);
        if (_lyricsReleased)
            ReloadLyricsIfReleased();
        else if (_lyrics.Count == 0 && _player.CurrentTrack is TrackItem curTrack)
            _ = LoadLyricsAsync(curTrack, _playTrackCts?.Token ?? CancellationToken.None);

        _desktopLyricsWindow.Show();
        UpdateDesktopLyricsToggleVisual();
        _desktopLyricsWindow.EnsureTopmostNoActivate();
        SyncDesktopLyricsContent(reloadList: true);
    }

    private void HideDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
            _desktopLyricsWindow.Hide();
    }

    private void SyncDesktopLyricsContent(bool reloadList)
    {
        if (_desktopLyricsWindow == null || !_desktopLyricsWindow.IsVisible)
            return;

        if (reloadList)
            _desktopLyricsWindow.SetLyricsList(_lyrics, _player.CurrentTrack);

        bool hasTrans = _lyrics.Any(l => l.HasTranslation);
        _desktopLyricsWindow.SetTrackFallback(_player.CurrentTrack, hasTrans);
        _desktopLyricsWindow.SetTranslationState(_settings.ShowLyricsTranslation, hasTrans);
        _desktopLyricIndex = -2;
        UpdateDesktopLyricPosition(_player.Position);
    }

    private void UpdateDesktopLyricPosition(TimeSpan pos)
    {
        if (_desktopLyricsWindow == null || !_desktopLyricsWindow.IsVisible)
            return;

        if (_lyrics.Count == 0)
        {
            if (_desktopLyricIndex != -1)
            {
                _desktopLyricIndex = -1;
                _desktopLyricsWindow.UpdateActiveLine(-1, null);
            }
            return;
        }

        int newIndex = -1;
        for (int i = 0; i < _lyrics.Count; i++)
        {
            if (_lyrics[i].Time <= pos + TimeSpan.FromMilliseconds(120))
                newIndex = i;
            else
                break;
        }

        if (newIndex == _desktopLyricIndex)
            return;

        _desktopLyricIndex = newIndex;
        _desktopLyricsWindow.UpdateActiveLine(newIndex, newIndex >= 0 ? _lyrics[newIndex] : null);
    }

    private bool _createdGroupOpen = true;

    private void ToggleCreatedHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(CreatedPlaylistsHost, CreatedPlaylistsTranslate, CreatedChevronRotate, ref _createdGroupOpen);

    /// <summary>侧边栏歌单/专辑分组的平滑手风琴展开与收起动画（高度 + 透明 + 微位移 + 箭头旋转）。</summary>
    private static void ToggleSidebarGroup(Border host, TranslateTransform slide, RotateTransform chevronRotate, ref bool isOpen)
    {
        isOpen = !isOpen;
        bool opening = isOpen;

        var ease = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseInOut };
        var heightDur = TimeSpan.FromMilliseconds(opening ? 240 : 210);
        var fadeDur = TimeSpan.FromMilliseconds(opening ? 210 : 165);
        var rotDur = TimeSpan.FromMilliseconds(200);

        chevronRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(opening ? 0.0 : -90.0, rotDur) { EasingFunction = ease });

        if (opening)
        {
            host.BeginAnimation(MaxHeightProperty, null);
            host.MaxHeight = double.PositiveInfinity;
            host.Visibility = Visibility.Visible;

            double availW = host.ActualWidth > 10 ? host.ActualWidth : 236;
            host.Measure(new Size(availW, double.PositiveInfinity));
            double targetH = Math.Max(host.DesiredSize.Height, 1.0);
            double startH = host.ActualHeight > 0 && host.ActualHeight < targetH ? host.ActualHeight : 0.0;

            var heightAnim = new DoubleAnimation(startH, targetH, heightDur) { EasingFunction = ease };
            heightAnim.Completed += (_, _) =>
            {
                if (host.Visibility == Visibility.Visible && host.Opacity > 0.5)
                {
                    host.BeginAnimation(MaxHeightProperty, null);
                    host.MaxHeight = double.PositiveInfinity;
                }
            };
            host.BeginAnimation(MaxHeightProperty, heightAnim);
            host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity < 0.9 ? host.Opacity : 0.0, 1.0, fadeDur) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6.0, 0.0, fadeDur) { EasingFunction = ease });
        }
        else
        {
            double startH = host.ActualHeight > 0 ? host.ActualHeight : host.DesiredSize.Height;
            var heightAnim = new DoubleAnimation(startH, 0.0, heightDur) { EasingFunction = ease };
            heightAnim.Completed += (_, _) =>
            {
                if (host.Opacity <= 0.05)
                {
                    host.Visibility = Visibility.Collapsed;
                }
            };
            host.BeginAnimation(MaxHeightProperty, heightAnim);
            host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity, 0.0, fadeDur) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, -6.0, fadeDur) { EasingFunction = ease });
        }
    }

    private void FloatingGlass_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isSidebarAnimating)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
    }



    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFullscreenProportions();
        UpdateTopBarCompactLayout();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
    }

    private LiquidGlassSnapshots? _currentGlassSnapshots;
    private HashSet<PanelGlass>? _openGlassPanels;

    internal void RegisterGlassPanel(PanelGlass panel)
    {
        (_openGlassPanels ??= []).Add(panel);
        ApplyPanelGlass(panel, animate: false);
    }

    internal void UnregisterGlassPanel(PanelGlass panel) => _openGlassPanels?.Remove(panel);

    private void UpdateOpenGlassPanels(bool animate = false)
    {
        if (_openGlassPanels == null) return;
        foreach (var panel in _openGlassPanels) ApplyPanelGlass(panel, animate);
    }

    private void ApplyPanelGlass(PanelGlass panel, bool animate)
    {
        string intensity = NormalizedGlassIntensity;
        var image = intensity == "Off" ? null : _currentGlassSnapshots?.Panel;
        panel.Tint.Background = ThemeBrush("SettingsTint" + (image == null ? "Off" : intensity));
        if (image == null)
        {
            panel.ClearImages();
            return;
        }
        CrossfadeGlassPair(animate ? panel : null, panel.Previous, panel.PreviousBrush,
            panel.Current, panel.CurrentBrush, image, 1.0, _glassRenderGeneration);
    }
    private System.Windows.Media.Imaging.BitmapSource? _lastCoverSourceForGlass;
    private LiquidGlassRefractionEffect? _playerBarRefractionEffect;
    private int _glassRenderGeneration;

    private string NormalizedGlassIntensity => _settings.GlassIntensity switch
    {
        "Off" => "Off",
        "High" or "Strong" => "High",
        _ => "Standard"
    };

    private System.Windows.Media.Effects.BlurEffect? _playerBarLiveBlurEffect;

    /// <summary>
    /// 统一管理实时 VisualBrush + BlurEffect + 边缘折射 ShaderEffect 的挂载与彻底释放：
    /// 仅在 High（强）档且非侧边栏动画期间启用；Standard / Off 档全部置空 Visual 与 Effect，零滚动 GPU 开销。
    /// </summary>
    private void SetLiveVisualBrushActive(bool active)
    {
        if (active && NormalizedGlassIntensity == "High" && !_isSidebarAnimating)
        {
            _playerBarLiveBlurEffect ??= new System.Windows.Media.Effects.BlurEffect { Radius = 7.5, RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
            _playerBarRefractionEffect ??= new LiquidGlassRefractionEffect
            {
                RefractionStrength = 0.035,
                ChromaticAberration = 0.008
            };

            if (PlayerBarLiveBrush != null) PlayerBarLiveBrush.Visual = MainViewportLayer;
            if (PlayerBarLiveBackdrop != null)
            {
                PlayerBarLiveBackdrop.Effect = _playerBarLiveBlurEffect;
                PlayerBarLiveBackdrop.Visibility = Visibility.Visible;
            }
            if (PlayerBarLiveRefractHost != null)
            {
                if (TopPlayerBarBorder != null && TopPlayerBarBorder.ActualWidth > 1 && TopPlayerBarBorder.ActualHeight > 1)
                    _playerBarRefractionEffect.ControlSize = new Point(TopPlayerBarBorder.ActualWidth, TopPlayerBarBorder.ActualHeight);
                PlayerBarLiveRefractHost.Effect = _playerBarRefractionEffect;
            }
        }
        else
        {
            if (PlayerBarLiveBrush != null) PlayerBarLiveBrush.Visual = null;
            if (PlayerBarLiveBackdrop != null)
            {
                PlayerBarLiveBackdrop.Effect = null;
                PlayerBarLiveBackdrop.Visibility = Visibility.Collapsed;
            }
            if (PlayerBarLiveRefractHost != null) PlayerBarLiveRefractHost.Effect = null;
        }
    }

    /// <summary>同步底栏、待播清单与设置弹窗的玻璃坐标，侧栏直接透出全局背景。</summary>
    private void UpdateGlassBackdropRects()
    {
        try
        {
            double rootW = RootGrid?.ActualWidth ?? 0;
            double rootH = RootGrid?.ActualHeight ?? 0;
            if (rootW <= 1 || rootH <= 1)
                return;

            SyncPanelGlassViewbox(TopPlayerBarBorder, PlayerBarGlassClipHost, PlayerBarGlassClip, PlayerBarAmbientPrevBrush, PlayerBarAmbientCurrBrush, rootW, rootH);
            if (_openGlassPanels != null)
                foreach (var panel in _openGlassPanels) panel.SyncViewbox();
            SyncPanelGlassViewbox(QueuePanel, QueueGlassClipHost, QueueGlassClip, QueueGlassPrevBrush, QueueGlassCurrBrush, rootW, rootH);

            SyncLiveViewportGlassBrush(TopPlayerBarBorder, PlayerBarLiveBackdrop, PlayerBarLiveBrush, pad: 20.0);

            if (_playerBarRefractionEffect != null && TopPlayerBarBorder != null && TopPlayerBarBorder.ActualWidth > 1 && TopPlayerBarBorder.ActualHeight > 1)
            {
                var ctrlSize = new Point(TopPlayerBarBorder.ActualWidth, TopPlayerBarBorder.ActualHeight);
                if (_playerBarRefractionEffect.ControlSize != ctrlSize)
                    _playerBarRefractionEffect.ControlSize = ctrlSize;
            }
        }
        catch { }
    }

    private void SyncLiveViewportGlassBrush(FrameworkElement? panel, UIElement? liveBackdrop, VisualBrush? liveBrush, double pad = 24.0)
    {
        if (panel == null || !panel.IsVisible)
            return;
        double pw = panel.ActualWidth;
        double ph = panel.ActualHeight;
        if (double.IsNaN(pw) || double.IsInfinity(pw) || pw <= 1 ||
            double.IsNaN(ph) || double.IsInfinity(ph) || ph <= 1)
            return;
        if (liveBackdrop == null || liveBackdrop.Visibility != Visibility.Visible || liveBrush == null)
            return;
        if (MainViewportLayer == null)
            return;
        double vw = MainViewportLayer.ActualWidth;
        double vh = MainViewportLayer.ActualHeight;
        if (double.IsNaN(vw) || double.IsInfinity(vw) || vw <= 1 ||
            double.IsNaN(vh) || double.IsInfinity(vh) || vh <= 1)
            return;

        Point p = panel.TranslatePoint(new Point(0, 0), MainViewportLayer);
        if (double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y))
            return;

        var vb = new Rect(p.X - pad, p.Y - pad, pw + pad * 2, ph + pad * 2);
        if (vb.Width <= 0 || vb.Height <= 0 || double.IsNaN(vb.Width) || double.IsNaN(vb.Height))
            return;

        if (liveBrush.Viewbox != vb)
            liveBrush.Viewbox = vb;
    }

    private void SyncPanelGlassViewbox(
        FrameworkElement? panel,
        FrameworkElement? clipHost,
        RectangleGeometry? clipRect,
        ImageBrush? prevBrush,
        ImageBrush? currBrush,
        double rootW,
        double rootH)
    {
        if (panel == null || !panel.IsVisible)
            return;
        double pw = panel.ActualWidth;
        double ph = panel.ActualHeight;
        if (double.IsNaN(pw) || double.IsInfinity(pw) || pw <= 1 ||
            double.IsNaN(ph) || double.IsInfinity(ph) || ph <= 1 ||
            double.IsNaN(rootW) || double.IsInfinity(rootW) || rootW <= 1 ||
            double.IsNaN(rootH) || double.IsInfinity(rootH) || rootH <= 1)
            return;

        if (clipHost != null && clipRect != null &&
            !double.IsNaN(clipHost.ActualWidth) && clipHost.ActualWidth > 0 &&
            !double.IsNaN(clipHost.ActualHeight) && clipHost.ActualHeight > 0)
        {
            var rect = new Rect(0, 0, clipHost.ActualWidth, clipHost.ActualHeight);
            if (clipRect.Rect != rect)
                clipRect.Rect = rect;
        }

        if (prevBrush == null || currBrush == null)
            return;

        Point topLeft = panel.TranslatePoint(new Point(0, 0), RootGrid);
        if (double.IsNaN(topLeft.X) || double.IsInfinity(topLeft.X) ||
            double.IsNaN(topLeft.Y) || double.IsInfinity(topLeft.Y))
            return;

        double x = Math.Clamp(topLeft.X / rootW, 0.0, 0.99);
        double y = Math.Clamp(topLeft.Y / rootH, 0.0, 0.99);
        double w = Math.Clamp(pw / rootW, 0.01, 1.0 - x);
        double h = Math.Clamp(ph / rootH, 0.01, 1.0 - y);
        var vb = new Rect(x, y, w, h);

        if (prevBrush.Viewbox != vb) prevBrush.Viewbox = vb;
        if (currBrush.Viewbox != vb) currBrush.Viewbox = vb;
    }

    /// <summary>Share the ambient backdrop and select a neutral tint for the active glass mode.</summary>
    private void ApplyGlassMaterialStyling()
    {
        if (PlayerBarGlassTint == null)
            return;

        string intensity = NormalizedGlassIntensity;
        bool isOff = intensity == "Off";
        bool isStrong = intensity == "High";

        // 按三档画质挂载或彻底卸载实时 VisualBrush / BlurEffect / 折射 ShaderEffect
        SetLiveVisualBrushActive(isStrong && !_isSidebarAnimating);
        SetGlassLayersVisible(!isOff);
        PlayerBarGlassTint.Background = ThemeBrush("PlayerTint" + intensity);
        if (QueueGlassTint != null) QueueGlassTint.Background = ThemeBrush("PanelTint" + intensity);
        UpdateOpenGlassPanels();
    }

    private void SetGlassLayersVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        if (ShellAmbientSurfaceHost != null) ShellAmbientSurfaceHost.Visibility = vis;
        if (ShellAmbientGlassPrev != null) ShellAmbientGlassPrev.Visibility = vis;
        if (ShellAmbientGlassCurr != null) ShellAmbientGlassCurr.Visibility = vis;
        if (PlayerBarAmbientPrev != null) PlayerBarAmbientPrev.Visibility = vis;
        if (PlayerBarAmbientCurr != null) PlayerBarAmbientCurr.Visibility = vis;
        if (QueueGlassPrev != null) QueueGlassPrev.Visibility = vis;
        if (QueueGlassCurr != null) QueueGlassCurr.Visibility = vis;
    }

    private void ReleaseLiquidGlassSnapshots()
    {
        Interlocked.Increment(ref _glassRenderGeneration);
        _currentGlassSnapshots = null;
        if (ShellAmbientGlassPrev != null) ShellAmbientGlassPrev.Source = null;
        if (ShellAmbientGlassCurr != null) ShellAmbientGlassCurr.Source = null;
        if (PlayerBarAmbientPrevBrush != null) PlayerBarAmbientPrevBrush.ImageSource = null;
        if (PlayerBarAmbientCurrBrush != null) PlayerBarAmbientCurrBrush.ImageSource = null;
        if (QueueGlassPrevBrush != null) QueueGlassPrevBrush.ImageSource = null;
        if (QueueGlassCurrBrush != null) QueueGlassCurrBrush.ImageSource = null;
        UpdateOpenGlassPanels();
    }

    /// <summary>切歌或切换玻璃强度时后台异步生成 3 档 480×270 冻结快照，并执行 350ms 双图层交叉淡入淡出。</summary>
    private async Task RefreshLiquidGlassSnapshotsAsync(CancellationToken ct = default)
    {
        if (_isInLowPowerBackground)
            return;

        string intensity = NormalizedGlassIntensity;
        if (intensity == "Off")
        {
            ReleaseLiquidGlassSnapshots();
            return;
        }

        int gen = Interlocked.Increment(ref _glassRenderGeneration);
        var cover = _lastCoverSourceForGlass;
        var palette = _lastCoverPalette;
        bool isStrong = intensity == "High";

        LiquidGlassSnapshots? snapshots;
        try
        {
            snapshots = await Task.Run(() => LiquidGlassService.GenerateSnapshots(cover, palette, intensity), ct);
        }
        catch (OperationCanceledException) { return; }
        catch { return; }

        if (snapshots == null || ct.IsCancellationRequested || gen != _glassRenderGeneration || _isInLowPowerBackground)
            return;

        _currentGlassSnapshots = snapshots;

        // 1) 主壳体大表面流光氛围（Surface 档 40-46px 模糊；底图常亮 + 顶层单向淡入）
        double shellOpacity = isStrong ? 0.80 : 0.60;
        CrossfadeShellAmbientImage(snapshots.Surface, shellOpacity, gen);

        // 2) 小控件档（12-20px 模糊 + 略提亮度）：底部播放栏底层专辑氛围色（与实时滚动层叠加）
        CrossfadeGlassPair(TopPlayerBarBorder, PlayerBarAmbientPrev, PlayerBarAmbientPrevBrush, PlayerBarAmbientCurr, PlayerBarAmbientCurrBrush, snapshots.SmallControl, 1.0, gen);

        // 3) 大面板档（24-30px 模糊）：待播清单、设置、对话框和菜单
        CrossfadeGlassPair(QueuePanel, QueueGlassPrev, QueueGlassPrevBrush, QueueGlassCurr, QueueGlassCurrBrush, snapshots.Panel, 1.0, gen);
        UpdateOpenGlassPanels(animate: true);

        UpdateGlassBackdropRects();
    }

    private void CrossfadeShellAmbientImage(System.Windows.Media.Imaging.BitmapSource newBmp, double targetOpacity, int gen)
    {
        if (ShellAmbientSurfaceHost == null || ShellAmbientGlassPrev == null || ShellAmbientGlassCurr == null) return;

        // 外层容器统一承载目标不透明度；内部 Prev 永远为 1.0，Curr 仅单向 0.0 -> 1.0 淡入，数学上 0% 透底闪烁！
        ShellAmbientSurfaceHost.Opacity = targetOpacity;

        var baseSource = (ShellAmbientGlassCurr.Opacity > 0.5 && ShellAmbientGlassCurr.Source != null)
            ? ShellAmbientGlassCurr.Source
            : (ShellAmbientGlassPrev.Source ?? ShellAmbientGlassCurr.Source);
        ShellAmbientGlassPrev.BeginAnimation(OpacityProperty, null);
        ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, null);

        if (baseSource != null)
        {
            ShellAmbientGlassPrev.Source = baseSource;
            ShellAmbientGlassPrev.Opacity = 1.0;
            ShellAmbientGlassCurr.Source = newBmp;
            ShellAmbientGlassCurr.Opacity = 0.0;

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(350)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _glassRenderGeneration)
                    return;
                ShellAmbientGlassPrev.Source = newBmp;
                ShellAmbientGlassPrev.Opacity = 1.0;
                ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, null);
                ShellAmbientGlassCurr.Opacity = 0.0;
            };
            ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            ShellAmbientGlassPrev.Source = newBmp;
            ShellAmbientGlassPrev.Opacity = 1.0;
            ShellAmbientGlassCurr.Opacity = 0.0;
            ShellAmbientSurfaceHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void CrossfadeGlassPair(
        FrameworkElement? host,
        Border? prevLayer,
        ImageBrush? prevBrush,
        Border? currLayer,
        ImageBrush? currBrush,
        System.Windows.Media.Imaging.BitmapSource newBmp,
        double targetOpacity,
        int gen)
    {
        if (prevLayer == null || prevBrush == null || currLayer == null || currBrush == null)
            return;

        prevLayer.BeginAnimation(OpacityProperty, null);
        currLayer.BeginAnimation(OpacityProperty, null);

        // 隐藏态面板直接固化到底层 Prev，零动画开销
        if (host == null || !host.IsVisible)
        {
            prevBrush.ImageSource = newBmp;
            prevLayer.Opacity = targetOpacity;
            currLayer.Opacity = 0.0;
            return;
        }

        var existing = (currLayer.Opacity > 0.5 && currBrush.ImageSource != null)
            ? currBrush.ImageSource
            : (prevBrush.ImageSource ?? currBrush.ImageSource);
        if (existing != null)
        {
            // 底图 Prev 常亮 1.0 垫底，顶层 Curr 单向 0 -> targetOpacity 淡入，完成后固化到 Prev 并重置 Curr=0
            prevBrush.ImageSource = existing;
            prevLayer.Opacity = targetOpacity;
            currBrush.ImageSource = newBmp;
            currLayer.Opacity = 0.0;

            var fadeIn = new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(350)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _glassRenderGeneration)
                    return;
                prevBrush.ImageSource = newBmp;
                prevLayer.Opacity = targetOpacity;
                currLayer.BeginAnimation(OpacityProperty, null);
                currLayer.Opacity = 0.0;
            };
            currLayer.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            prevBrush.ImageSource = newBmp;
            prevLayer.Opacity = 0.0;
            currLayer.Opacity = 0.0;
            prevLayer.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(300)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void UpdateGlassIntensityVisuals()
    {
        if (GlassOptOff == null || GlassOptStandard == null || GlassOptStrong == null) return;
        var activeBg = ThemeBrush("ThemeAccentSoftBrush");
        var normalFg = ThemeBrush("ThemeTextSecondary");
        string mode = NormalizedGlassIntensity;

        (Button Btn, string Key)[] opts =
        [
            (GlassOptOff, "Off"),
            (GlassOptStandard, "Standard"),
            (GlassOptStrong, "High")
        ];
        foreach (var (btn, key) in opts)
        {
            bool active = mode == key;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? ThemeBrush("ThemeTextPrimary") : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void GlassIntensity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string intensity)
        {
            string normalized = intensity is "Off" or "High" ? intensity : "Standard";
            if (string.Equals(NormalizedGlassIntensity, normalized, StringComparison.OrdinalIgnoreCase) && _settings.GlassQualityUserCustomized)
                return;

            _settings.GlassIntensity = normalized;
            _settings.GlassQualityUserCustomized = true;
            AppSettingsService.Save(_settings);
            UpdateGlassIntensityVisuals();
            ApplyGlassMaterialStyling();
            UpdateGlassBackdropRects();
            _ = RefreshLiquidGlassSnapshotsAsync();
        }
    }

    // 窄窗口时先收起音量滑杆，给歌曲信息和两侧按钮留出空间。
    // 静音按钮保留，窄窗下仍然能一键静音。
    private void UpdateTopBarCompactLayout()
    {
        VolumeSlider.Visibility = ActualWidth < 1060 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateFullscreenProportions()
    {
        UpdateImmersiveCoverLayout();
        if (_isCoverFocusMode && ImmersiveContentGrid.ActualWidth > 0)
        {
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = ImmersiveContentGrid.ActualWidth * 0.27;
        }
    }

    private void SetImmersiveArtwork(ImageSource artwork, Stretch stretch)
    {
        BigCoverImage.Stretch = stretch;
        BigCoverImage.Source = artwork;
        UpdateImmersiveCoverLayout();
    }

    private void UpdateImmersiveCoverLayout()
    {
        // Scale immersive lyrics artwork proportionally on large/fullscreen displays
        double coverSize = Math.Clamp(Math.Min(ActualWidth * 0.28, ActualHeight * 0.46), 280, 440);
        double width = coverSize;
        double height = coverSize;
        if (BigCoverImage.Stretch == Stretch.Uniform && BigCoverImage.Source is { } artwork &&
            double.IsFinite(artwork.Width) && artwork.Width > 0 &&
            double.IsFinite(artwork.Height) && artwork.Height > 0)
        {
            double scale = coverSize / Math.Max(artwork.Width, artwork.Height);
            width = artwork.Width * scale;
            height = artwork.Height * scale;
        }
        BigCoverContainer.Width = width;
        BigCoverContainer.Height = height;
        BigCoverClip.Rect = new Rect(0, 0, width, height);
        ImmersiveLeftColumn.Width = coverSize + 14;
    }

    #region Settings Drawer

    private bool _isSettingsOpen;

    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => OpenSettingsPanel();

    private void OpenSettingsPanel()
    {
        if (_isSettingsOpen)
            return;

        SetSourceSettingsPage(false);
        RefreshInstalledSources();
        ShowSettingsOverlay();
        RefreshSettingsDynamicInfo();
        // 延迟到首帧动画启动后再读进程内存与磁盘缓存快照，避免阻塞首帧掉帧
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            RefreshLiveMemoryLabel();
            RefreshLiveDiskCacheLabel();
        });
    }

    internal static void AnimateModal(FrameworkElement overlay, FrameworkElement card,
        TranslateTransform offset, bool opening, Action? onClosed = null, Border? scrim = null)
    {
        var ease = opening ? (IEasingFunction)SharedEaseOutQuart : SharedEaseInCubic;
        card.CacheMode = new BitmapCache { EnableClearType = true };
        var fade = new DoubleAnimation(opening ? 0 : overlay.Opacity, opening ? 1 : 0,
            TimeSpan.FromMilliseconds(opening ? 200 : 160)) { EasingFunction = ease };
        if (scrim != null)
        {
            scrim.Visibility = Visibility.Visible;
            scrim.BeginAnimation(OpacityProperty, fade);
        }
        fade.Completed += (_, _) =>
        {
            card.CacheMode = null;
            if (!opening) onClosed?.Invoke();
        };
        overlay.BeginAnimation(OpacityProperty, fade);
        offset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(opening ? 18 : offset.Y, opening ? 0 : 14,
                TimeSpan.FromMilliseconds(opening ? 240 : 160)) { EasingFunction = ease });
    }

    private void ShowSettingsOverlay()
    {
        if (_isSettingsOpen) return;
        _isSettingsOpen = true;
        SettingsOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
        AnimateModal(SettingsOverlay, SettingsCard, SettingsCardTranslate, opening: true);
    }

    private void CloseSettingsPanel()
    {
        if (!_isSettingsOpen && SettingsOverlay.Visibility != Visibility.Visible) return;
        _isSettingsOpen = false;
        ActionPopup.IsOpen = false;
        AnimateModal(SettingsOverlay, SettingsCard, SettingsCardTranslate, opening: false, () =>
        {
            if (!_isSettingsOpen) SettingsOverlay.Visibility = Visibility.Collapsed;
        });
    }


    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettingsPanel();

    private void SettingsBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseSettingsPanel();

    private void SettingsCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void UpdateFadePresetVisuals()
    {
        if (FadeOpt0 == null) return;
        var activeBg = ThemeBrush("ThemeAccentSoftBrush");
        var normalFg = ThemeBrush("ThemeTextSecondary");
        int ms = _settings.PauseFadeMs;

        (Button Btn, int Value)[] opts =
        [
            (FadeOpt0, 0),
            (FadeOpt400, 400),
            (FadeOpt650, 650),
            (FadeOpt1000, 1000)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = ms == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? ThemeBrush("ThemeTextPrimary") : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateFpsPresetVisuals()
    {
        if (FpsOpt30 == null) return;
        var activeBg = ThemeBrush("ThemeAccentSoftBrush");
        var normalFg = ThemeBrush("ThemeTextSecondary");
        int fps = _settings.TargetFps is 30 or 60 or 120 ? _settings.TargetFps : 0;

        (Button Btn, int Value)[] opts =
        [
            (FpsOpt30, 30),
            (FpsOpt60, 60),
            (FpsOpt120, 120),
            (FpsOptVsync, 0)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = fps == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? ThemeBrush("ThemeTextPrimary") : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshSettingsDynamicInfo()
    {
        UpdateQualityBadgeTexts();
        UpdateFadePresetVisuals();
        UpdateLyricsBgStyleVisuals();
        UpdateFpsPresetVisuals();
        UpdateBilibiliAccount();
        RefreshLiveDiskCacheLabel();
        RefreshLiveMemoryLabel();
    }

    private void OpenAppDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = MediaIdentity.DataDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开目录：{ex.Message}");
        }
    }



    private void PerformanceOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;

        _settings.UltraLowMemoryMode = false;
        if (ChkAutoHideMaster != null)
            _settings.AutoHideImmersiveControls = ChkAutoHideMaster.IsChecked == true;
        if (ChkAutoHideLyrics != null)
            _settings.AutoHideOnLyricsPage = ChkAutoHideLyrics.IsChecked == true;
        if (ChkAutoHideCoverFocus != null)
            _settings.AutoHideOnCoverFocusPage = ChkAutoHideCoverFocus.IsChecked == true;
        if (AutoHideSubPanel != null)
            AutoHideSubPanel.Visibility = _settings.AutoHideImmersiveControls ? Visibility.Visible : Visibility.Collapsed;
        SyncImmersiveAutoHideTimer();
        _settings.EnableLyricBlur = ChkLyricBlur.IsChecked == true;
        if (ChkCoverRhythm != null)
            _settings.EnableCoverRhythm = ChkCoverRhythm.IsChecked == true;
        if (ChkLyricsVisualizer != null)
            _settings.EnableLyricsVisualizer = ChkLyricsVisualizer.IsChecked == true;
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;

        if (!_settings.EnableAmbientMotion)
            PauseAmbientMotion();
        else if (_isLyricsViewOpen)
            ResumeAmbientMotion();

        if (!_settings.EnableLyricBlur)
        {
            foreach (var l in _lyrics) l.BlurRadius = 0;
        }
        if (!_settings.EnableCoverRhythm)
        {
            if (BigCoverBeatScale != null) { BigCoverBeatScale.ScaleX = 1.0; BigCoverBeatScale.ScaleY = 1.0; }
            if (BigCoverBeatRotate != null) BigCoverBeatRotate.Angle = 0.0;
            if (BigCoverAuraScale != null) { BigCoverAuraScale.ScaleX = 1.0; BigCoverAuraScale.ScaleY = 1.0; }
            if (BigCoverAura != null) BigCoverAura.Opacity = 0.24;
        }

        if (_isLyricsViewOpen)
        {
            if (_settings.EnableAmbientMotion || _settings.EnableCoverRhythm || _settings.EnableLyricsVisualizer)
                StartCoverRhythm();
            else
                StopCoverRhythm();
        }

        AppSettingsService.Save(_settings);
        RefreshLiveMemoryLabel();
    }

    private string NormalizedLyricsBgStyle =>
        string.Equals(_settings.LyricsBackgroundStyle, "DominantBlur", StringComparison.OrdinalIgnoreCase)
        || string.Equals(_settings.LyricsBackgroundStyle, "FluidGlow", StringComparison.OrdinalIgnoreCase)
            ? "DominantBlur"
            : "CinematicCover";

    private bool IsCoverBlurBackdrop => NormalizedLyricsBgStyle == "CinematicCover";

    private static readonly Brush CinematicSideFeatherMask = CreateCinematicSideFeatherMask();

    private static Brush CreateCinematicSideFeatherMask()
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5)
        };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.16));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.84));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
        mask.Freeze();
        return mask;
    }

    private void ApplyLyricsBackgroundStyleVisuals()
    {
        bool isCinematic = NormalizedLyricsBgStyle == "CinematicCover";

        if (AmbientBaseBrush != null && isCinematic)
            AmbientBaseBrush.Color = Color.FromRgb(5, 5, 8);

        if (LyricsMeshImage1 != null)
        {
            LyricsMeshImage1.Visibility = isCinematic ? Visibility.Visible : Visibility.Collapsed;
            LyricsMeshImage1.Stretch = Stretch.UniformToFill;
            LyricsMeshImage1.OpacityMask = null;
            LyricsMeshImage1.Opacity = 0.0;
        }
        if (LyricsMeshPrevImage != null)
        {
            LyricsMeshPrevImage.Visibility = isCinematic ? Visibility.Visible : Visibility.Collapsed;
            LyricsMeshPrevImage.Stretch = Stretch.UniformToFill;
            LyricsMeshPrevImage.OpacityMask = null;
            LyricsMeshPrevImage.Opacity = isCinematic ? 1.0 : 0.0;
        }
        if (Mesh1Scale != null)
        {
            Mesh1Scale.ScaleX = 1.10;
            Mesh1Scale.ScaleY = 1.10;
        }
        if (Mesh1Rotate != null)
            Mesh1Rotate.Angle = 0;
        if (Mesh1Translate != null)
        {
            Mesh1Translate.X = 0;
            Mesh1Translate.Y = 0;
        }
        if (LyricsMeshImage2 != null)
        {
            LyricsMeshImage2.Visibility = Visibility.Collapsed;
            LyricsMeshImage2.Opacity = 0.0;
        }
        if (AmbientBlobsLayer != null)
        {
            AmbientBlobsLayer.Visibility = isCinematic ? Visibility.Collapsed : Visibility.Visible;
            AmbientBlobsLayer.Opacity = isCinematic ? 0.0 : 0.88;
        }
        // 流光氛围模式下关闭多余的全屏渐变叠层（色彩、暗角与动态压暗已预烘焙进纹理），仅保留 1:1 原像素微弱防色带噪点层
        if (LyricsCoverScrimLayer != null)
        {
            LyricsCoverScrimLayer.Visibility = isCinematic ? Visibility.Collapsed : Visibility.Visible;
            LyricsCoverScrimLayer.Opacity = isCinematic ? 0.0 : 0.42;
        }
        if (LyricsCoverVignetteLayer != null)
            LyricsCoverVignetteLayer.Visibility = Visibility.Collapsed;
        if (LyricsDitherLayer != null)
        {
            LyricsDitherLayer.Visibility = Visibility.Visible;
            LyricsDitherLayer.Opacity = 0.009;
        }
    }

    private void UpdateLyricsBgStyleVisuals()
    {
        if (LyricsBgOptCinematic == null || LyricsBgOptDominant == null) return;
        var activeBg = ThemeBrush("ThemeAccentSoftBrush");
        var normalFg = ThemeBrush("ThemeTextSecondary");
        bool isCinematic = NormalizedLyricsBgStyle == "CinematicCover";

        LyricsBgOptCinematic.Background = isCinematic ? activeBg : Brushes.Transparent;
        LyricsBgOptCinematic.Foreground = isCinematic ? ThemeBrush("ThemeTextPrimary") : normalFg;
        LyricsBgOptCinematic.FontWeight = isCinematic ? FontWeights.SemiBold : FontWeights.Normal;
        LyricsBgOptDominant.Background = !isCinematic ? activeBg : Brushes.Transparent;
        LyricsBgOptDominant.Foreground = !isCinematic ? ThemeBrush("ThemeTextPrimary") : normalFg;
        LyricsBgOptDominant.FontWeight = !isCinematic ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private async void LyricsBgStyle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string style)
        {
            if (string.Equals(_settings.LyricsBackgroundStyle, style, StringComparison.OrdinalIgnoreCase))
                return;

            _settings.LyricsBackgroundStyle = style;
            AppSettingsService.Save(_settings);
            UpdateLyricsBgStyleVisuals();
            ApplyLyricsBackgroundStyleVisuals();

            string normalized = NormalizedLyricsBgStyle;
            if (BigCoverImage?.Source is System.Windows.Media.Imaging.BitmapSource bmp)
            {
                if (normalized == "CinematicCover")
                {
                    var mesh = await Task.Run(() => CreateSoftMeshBitmap(bmp, normalized));
                    if (mesh != null)
                    {
                        _lastSoftMeshBitmap = mesh;
                        ApplyLyricsMeshWithCrossfade(mesh);
                    }
                }
                else
                {
                    var palette = await Task.Run(() => ColorExtractor.Extract(bmp));
                    AnimateAmbientPalette(palette);
                }
            }

            ShowToast(normalized == "CinematicCover" ? "歌词页背景已切换为：流光氛围" : "歌词页背景已切换为：主色弥散");
        }
    }

    private void FpsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int fps))
        {
            _settings.TargetFps = fps;
            FpsLimitLabel.ToolTip = FormatFpsStatusText(fps);
            UpdateFpsPresetVisuals();
            ApplyAmbientFrameRate(fps);
            AppSettingsService.Save(_settings);
            ShowToast(fps <= 0
                ? $"已切换为垂直同步（自动匹配显示器 {_monitorRefreshHz} Hz，重启生效）"
                : $"刷新率已设为 {fps} Hz（重启应用后全界面生效）");
        }
    }

    private void FadePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int ms))
        {
            _settings.PauseFadeMs = ms;
            _player.PauseFadeMs = ms;
            UpdateFadePresetVisuals();
            AppSettingsService.Save(_settings);
            ShowToast(ms <= 0 ? "已关闭暂停淡出" : $"暂停淡出已设为 {ms / 1000.0:0.##} 秒");
        }
    }

    private void FreeMemoryNow_Click(object sender, RoutedEventArgs e)
    {
        TrimIdleMemory();
        RefreshLiveMemoryLabel();
        ShowToast("已释放闲置内存");
    }

    private void RefreshLiveMemoryLabel()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            double mb = Math.Round(proc.WorkingSet64 / 1048576.0, 1);
            LiveMemoryText.Text = $"当前物理内存：{mb} MB";
        }
        catch { }
    }

    #endregion

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    private bool _isImmersiveCursorHidden;

    private void SetImmersiveCursorHidden(bool hidden)
    {
        if (_isImmersiveCursorHidden == hidden)
            return;
        _isImmersiveCursorHidden = hidden;
        Mouse.OverrideCursor = hidden ? Cursors.None : null;
        if (ImmersiveLyricsLayer != null)
        {
            ImmersiveLyricsLayer.ForceCursor = hidden;
            ImmersiveLyricsLayer.Cursor = hidden ? Cursors.None : null;
        }
        if (hidden)
            SetCursor(IntPtr.Zero);
        else
            Mouse.UpdateCursor();
    }

    private void ImmersiveLyricsLayer_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        var pos = e.GetPosition(ImmersiveLyricsLayer);
        if (Math.Abs(pos.X - _lastMousePos.X) < 3 && Math.Abs(pos.Y - _lastMousePos.Y) < 3)
            return;
        _lastMousePos = pos;

        if (_isImmersiveCursorHidden)
            SetImmersiveCursorHidden(false);
        if (_isImmersiveIdle)
            SetImmersiveIdleState(false);

        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void ImmersiveLyricsLayer_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_isImmersiveCursorHidden)
            SetImmersiveCursorHidden(false);
        if (_isLyricsViewOpen && !_isDraggingSlider && ShouldAutoHideImmersiveControlsNow)
        {
            _idleHideTimer.Stop();
            _idleHideTimer.Start();
        }
    }

    private void SetImmersiveIdleState(bool idle)
    {
        if (_isImmersiveIdle == idle)
            return;
        _isImmersiveIdle = idle;

        var dur = TimeSpan.FromMilliseconds(idle ? 550 : 240);
        var ease = SharedEaseOutCubic;

        ImmersiveTopBar.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, dur) { EasingFunction = ease });
        ImmersiveTopBar.IsHitTestVisible = !idle;

        // 仅隐去进度条、切歌/暂停按钮与音量条；歌名、歌手、专辑信息常驻保留并随封面一起柔和居中
        ImmersiveTransportPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0.0 : 1.0, dur) { EasingFunction = ease });
        ImmersiveTransportPanel.IsHitTestVisible = !idle;

        // 鼠标指针与控制台同步隐去/恢复（仅影响当前窗口，看视频同款体验）
        if (idle)
        {
            if (_isLyricsViewOpen && IsActive)
                SetImmersiveCursorHidden(true);
        }
        else
        {
            SetImmersiveCursorHidden(false);
        }

        var slideDur = TimeSpan.FromMilliseconds(idle ? 600 : 320);
        var coverYAnim = new DoubleAnimation(idle ? 44.0 : 0.0, slideDur) { EasingFunction = ease };
        // 控制台隐去后，歌名/歌手/专辑相对封面再多柔和下移 14px，拉开更舒展的画廊留白
        var infoYAnim = new DoubleAnimation(idle ? 58.0 : 0.0, slideDur) { EasingFunction = ease };
        BigCoverTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        BigCoverAuraTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        ImmersiveTrackInfoTranslate.BeginAnimation(TranslateTransform.YProperty, infoYAnim);
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_isReallyExiting)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _libraryLifetime.Cancel();
        _playlistCheck?.Cancel();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _globalHotkeys?.Dispose();
        _globalHotkeys = null;
        _smtc?.Dispose();
        _smtc = null;

        try
        {
            _volumeSaveTimer?.Stop();
            _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
            _settings.IsMuted = _player.IsMuted;
            SaveLastPlaybackState(saveToDisk: false);
            AppSettingsService.Save(_settings);
            if (_player.Queue.Count > 0)
            {
                long activeId = _player.CurrentTrack?.Id ?? _pendingResumeTrack?.Id ?? _player.Queue[0].Id;
                AppSettingsService.SaveLastQueue(_queueSourceName, _player.Queue, activeId);
            }
        }
        catch { }


        _reconnectCts?.Cancel();
        _reconnectCts?.Dispose();
        _qualityChangeCts?.Cancel();
        _loginCts?.Cancel();
        _sourceImport?.Cancel();
        _audioPrefetchCts?.Cancel();
        _playTrackCts?.Cancel();
        _playTrackCts?.Dispose();
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        _memoryTrimTimer.Stop();
        _idleTrimTimer.Stop();
        _fullscreenWatchTimer.Stop();
        _idleHideTimer.Stop();
        try { _desktopLyricsWindow?.Close(); } catch { }
        _desktopLyricsWindow = null;
        StopSmoothScroll();
        StopCoverRhythm();
        _peakMeter.Dispose();
        _taskbarPreview.Dispose();
        _player.Dispose();
        foreach (var buffer in _bufferedAudio.Values) TryDeleteAudio(buffer.Path);
        TryDeleteAudio(_workingAudioFile);
        foreach (var folder in _musicFolders) folder.Dispose();
        _imageCache.Dispose();
        _sourcePageCts?.Cancel();
        _detailRequest?.Cancel();
        _bilibili.Dispose();
        _library.Dispose();
        _lyricsMatcher.Dispose();
        _audioTransport.Dispose();
    }

    /// <summary>
    /// 供 App 的全局异常兜底调用。只提示、不抛出、不阻塞。
    /// </summary>
    public void NotifyUnhandledError()
        => ShowToast("操作出错了，已写入数据目录中的 crash.log");

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var ct = _toastCts.Token;

        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        try
        {
            await Task.Delay(2600, ct);
            ToastBanner.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
    }

    private static string FormatTime(TimeSpan ts)
        => ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";

    #endregion

    #region Apple Music Cover Rhythm Effect

    private readonly AudioPeakMeter _peakMeter = new();
    private bool _isCoverRhythmHooked;
    private long _lastBeatTicks;
    private double _beatEnvelope;
    private double _beatEnergyAvg;
    private double _beatPunch;
    private double _rhythmPhase;
    private double _fluidPhase;
    private System.Windows.Media.Imaging.BitmapSource? _lastSoftMeshBitmap;

    /// <summary>
    /// 根据所选背景风格生成低开销预模糊纹理：
    /// - "CinematicCover"（电影焦外）：截取封面视觉中心 78%，320x320 2 遍 r=3 电影镜头浅景深柔焦 + 影院暗房压光，清晰保留封面主体氛围；
    /// - "BlurredCover"（封面高斯）：截取封面视觉中心 72%，128x128 3 遍 r=9 深度柔化 + 深丝绒色调映射；
    /// - "FluidGlow"（流光渐变）：初版 v1.0.0 经典 64x64 2 遍 r=2 液态流光网格（配合双层放大旋转 + 4 团色斑）。
    /// </summary>
    private static System.Windows.Media.Imaging.BitmapSource? CreateSoftMeshBitmap(System.Windows.Media.Imaging.BitmapSource source, string style)
    {
        try
        {
            if (style == "FluidGlow")
            {
                // 还原 v1.0.0 初版经典液态流光网格：64x64 两次 radius=2 柔和模糊（配合双层放大旋转 + 4 团色斑）
                const int fluidSize = 64;
                var fluidScaled = new System.Windows.Media.Imaging.TransformedBitmap(source, new ScaleTransform(
                    (double)fluidSize / Math.Max(1, source.PixelWidth),
                    (double)fluidSize / Math.Max(1, source.PixelHeight)));
                var fluidFmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(fluidScaled, PixelFormats.Bgra32, null, 0);
                int fluidStride = fluidSize * 4;
                var fluidBuf = new byte[fluidSize * fluidStride];
                var fluidTmp = new byte[fluidSize * fluidStride];
                fluidFmt.CopyPixels(fluidBuf, fluidStride, 0);

                const int fr = 2;
                const int fdiv = fr * 2 + 1;
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int y = 0; y < fluidSize; y++)
                    {
                        int row = y * fluidStride;
                        for (int x = 0; x < fluidSize; x++)
                        {
                            int b = 0, g = 0, rr = 0;
                            for (int k = -fr; k <= fr; k++)
                            {
                                int sx = Math.Clamp(x + k, 0, fluidSize - 1) * 4;
                                b += fluidBuf[row + sx];
                                g += fluidBuf[row + sx + 1];
                                rr += fluidBuf[row + sx + 2];
                            }
                            int dst = row + x * 4;
                            fluidTmp[dst] = (byte)(b / fdiv);
                            fluidTmp[dst + 1] = (byte)(g / fdiv);
                            fluidTmp[dst + 2] = (byte)(rr / fdiv);
                            fluidTmp[dst + 3] = 255;
                        }
                    }
                    for (int x = 0; x < fluidSize; x++)
                    {
                        int col = x * 4;
                        for (int y = 0; y < fluidSize; y++)
                        {
                            int b = 0, g = 0, rr = 0;
                            for (int k = -fr; k <= fr; k++)
                            {
                                int sy = Math.Clamp(y + k, 0, fluidSize - 1) * fluidStride + col;
                                b += fluidTmp[sy];
                                g += fluidTmp[sy + 1];
                                rr += fluidTmp[sy + 2];
                            }
                            int dst = y * fluidStride + col;
                            fluidBuf[dst] = (byte)(b / fdiv);
                            fluidBuf[dst + 1] = (byte)(g / fdiv);
                            fluidBuf[dst + 2] = (byte)(rr / fdiv);
                            fluidBuf[dst + 3] = 255;
                        }
                    }
                }

                var fluidWb = System.Windows.Media.Imaging.BitmapSource.Create(fluidSize, fluidSize, 96, 96, PixelFormats.Bgra32, null, fluidBuf, fluidStride);
                fluidWb.Freeze();
                return fluidWb;
            }

            if (style == "CinematicCover")
            {
                // Apple Music 高饱和流光氛围背景（全封面适配、0% 全屏着色器开销、100% 不透明单层渲染）：
                // 1) 在 160x160 上做 3 遍 r=12 重度滑动窗口高斯模糊（等效 1080p/2K 下 Radius ≈ 100），彻底化开一切文字与轮廓成流动色块光晕；
                // 2) 提纯色彩饱和度 1.42x，避免重度模糊后画面发灰发脏；
                // 3) 统计封面平均亮度，动态加深暗色遮罩（深/中封面 ~26%~34%，高亮度/白底封面自动加深到 48%~55%）+ 微暗角；
                // 4) 输出纯净 512x512 光晕底图（绝不在低清底图里写入噪点，防色带由上方 1:1 原像素平铺的 LyricsDitherLayer 负责）。
                const int blurSize = 160;
                var bScaled = new System.Windows.Media.Imaging.TransformedBitmap(source, new ScaleTransform(
                    (double)blurSize / Math.Max(1, source.PixelWidth),
                    (double)blurSize / Math.Max(1, source.PixelHeight)));
                var bFmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(bScaled, PixelFormats.Bgra32, null, 0);
                int bStride = blurSize * 4;
                var bBuf = new byte[blurSize * bStride];
                var bTmp = new byte[blurSize * bStride];
                bFmt.CopyPixels(bBuf, bStride, 0);

                const int br = 12;
                const int bdiv = br * 2 + 1;
                for (int pass = 0; pass < 3; pass++)
                {
                    for (int y = 0; y < blurSize; y++)
                    {
                        int row = y * bStride;
                        int b = 0, g = 0, rr = 0;
                        for (int k = -br; k <= br; k++)
                        {
                            int sx = Math.Clamp(k, 0, blurSize - 1) * 4;
                            b += bBuf[row + sx];
                            g += bBuf[row + sx + 1];
                            rr += bBuf[row + sx + 2];
                        }
                        for (int x = 0; x < blurSize; x++)
                        {
                            int dst = row + x * 4;
                            bTmp[dst] = (byte)(b / bdiv);
                            bTmp[dst + 1] = (byte)(g / bdiv);
                            bTmp[dst + 2] = (byte)(rr / bdiv);
                            bTmp[dst + 3] = 255;

                            int remX = Math.Clamp(x - br, 0, blurSize - 1) * 4;
                            int addX = Math.Clamp(x + br + 1, 0, blurSize - 1) * 4;
                            b += bBuf[row + addX] - bBuf[row + remX];
                            g += bBuf[row + addX + 1] - bBuf[row + remX + 1];
                            rr += bBuf[row + addX + 2] - bBuf[row + remX + 2];
                        }
                    }
                    for (int x = 0; x < blurSize; x++)
                    {
                        int col = x * 4;
                        int b = 0, g = 0, rr = 0;
                        for (int k = -br; k <= br; k++)
                        {
                            int sy = Math.Clamp(k, 0, blurSize - 1) * bStride + col;
                            b += bTmp[sy];
                            g += bTmp[sy + 1];
                            rr += bTmp[sy + 2];
                        }
                        for (int y = 0; y < blurSize; y++)
                        {
                            int dst = y * bStride + col;
                            bBuf[dst] = (byte)(b / bdiv);
                            bBuf[dst + 1] = (byte)(g / bdiv);
                            bBuf[dst + 2] = (byte)(rr / bdiv);
                            bBuf[dst + 3] = 255;

                            int remY = Math.Clamp(y - br, 0, blurSize - 1) * bStride + col;
                            int addY = Math.Clamp(y + br + 1, 0, blurSize - 1) * bStride + col;
                            b += bTmp[addY] - bTmp[remY];
                            g += bTmp[addY + 1] - bTmp[remY + 1];
                            rr += bTmp[addY + 2] - bTmp[remY + 2];
                        }
                    }
                }

                // 统计柔化后封面平均亮度，动态决定暗色遮罩深度（深色 ~24%，高亮度/白底自动压到 48%~55%）
                double lumSum = 0.0;
                int lumCount = 0;
                for (int i = 0; i < bBuf.Length; i += 16)
                {
                    lumSum += (0.299 * bBuf[i + 2] + 0.587 * bBuf[i + 1] + 0.114 * bBuf[i]) / 255.0;
                    lumCount++;
                }
                double avgLum = lumCount > 0 ? lumSum / lumCount : 0.4;
                double darkScrimAlpha = Math.Clamp(0.22 + avgLum * 0.36, 0.22, 0.55);
                double keepFactor = 1.0 - darkScrimAlpha;

                // 双线性插值输出纯净 512x512 光晕底图（1.42x 提饱和 + 微暗角，不含任何放大颗粒噪点）
                const int outSize = 512;
                int outStride = outSize * 4;
                var outBuf = new byte[outSize * outStride];
                const double scale = (blurSize - 1) / (double)(outSize - 1);
                const double baseR = 6.0, baseG = 7.0, baseB = 12.0;

                for (int y = 0; y < outSize; y++)
                {
                    double sy = y * scale;
                    int y0 = (int)sy;
                    int y1 = Math.Min(blurSize - 1, y0 + 1);
                    double fy = sy - y0;
                    double v = y / (double)(outSize - 1);
                    double dy = (v - 0.5) * 1.38;
                    int row0 = y0 * bStride;
                    int row1 = y1 * bStride;
                    int outRow = y * outStride;

                    for (int x = 0; x < outSize; x++)
                    {
                        double sx = x * scale;
                        int x0 = (int)sx;
                        int x1 = Math.Min(blurSize - 1, x0 + 1);
                        double fx = sx - x0;

                        int i00 = row0 + x0 * 4;
                        int i10 = row0 + x1 * 4;
                        int i01 = row1 + x0 * 4;
                        int i11 = row1 + x1 * 4;

                        double w00 = (1.0 - fx) * (1.0 - fy);
                        double w10 = fx * (1.0 - fy);
                        double w01 = (1.0 - fx) * fy;
                        double w11 = fx * fy;

                        double b = (bBuf[i00] * w00 + bBuf[i10] * w10 + bBuf[i01] * w01 + bBuf[i11] * w11) / 255.0;
                        double g = (bBuf[i00 + 1] * w00 + bBuf[i10 + 1] * w10 + bBuf[i01 + 1] * w01 + bBuf[i11 + 1] * w11) / 255.0;
                        double red = (bBuf[i00 + 2] * w00 + bBuf[i10 + 2] * w10 + bBuf[i01 + 2] * w01 + bBuf[i11 + 2] * w11) / 255.0;

                        // 轻度暗部提对比 + 1.42x 高饱和提纯（Apple Music 宝石级透亮色泽）
                        b = Math.Pow(Math.Clamp(b, 0.0, 1.0), 1.15);
                        g = Math.Pow(Math.Clamp(g, 0.0, 1.0), 1.15);
                        red = Math.Pow(Math.Clamp(red, 0.0, 1.0), 1.15);

                        double lum = 0.299 * red + 0.587 * g + 0.114 * b;
                        const double sat = 1.42;
                        red = Math.Clamp(lum + (red - lum) * sat, 0.0, 1.0);
                        g = Math.Clamp(lum + (g - lum) * sat, 0.0, 1.0);
                        b = Math.Clamp(lum + (b - lum) * sat, 0.0, 1.0);

                        // 微暗角 + 动态压暗遮罩（纯净平滑过渡，不在此低清纹理里写入噪点）
                        double u = x / (double)(outSize - 1);
                        double dx = (u - 0.5) * 1.38;
                        double r2 = Math.Clamp(dx * dx + dy * dy, 0.0, 1.0);
                        double vig = (1.0 - 0.26 * r2) * keepFactor;

                        int di = outRow + x * 4;
                        outBuf[di] = (byte)Math.Clamp(baseB + (b * 255.0 - baseB) * vig, 0, 255);
                        outBuf[di + 1] = (byte)Math.Clamp(baseG + (g * 255.0 - baseG) * vig, 0, 255);
                        outBuf[di + 2] = (byte)Math.Clamp(baseR + (red * 255.0 - baseR) * vig, 0, 255);
                        outBuf[di + 3] = 255;
                    }
                }

                var cWb = System.Windows.Media.Imaging.BitmapSource.Create(outSize, outSize, 96, 96, PixelFormats.Bgra32, null, outBuf, outStride);
                cWb.Freeze();
                return cWb;
            }

            int srcW = Math.Max(1, source.PixelWidth);
            int srcH = Math.Max(1, source.PixelHeight);

            // 1. 截取专辑封面视觉中心（中央 72% 正方形区域，保留完整主体构图同时避开边缘黑/白框）
            int minSide = Math.Min(srcW, srcH);
            int cropSide = Math.Max(1, (int)Math.Round(minSide * 0.72));
            int cropX = Math.Clamp((srcW - cropSide) / 2, 0, Math.Max(0, srcW - cropSide));
            int cropY = Math.Clamp((srcH - cropSide) / 2, 0, Math.Max(0, srcH - cropSide));
            var cropped = new System.Windows.Media.Imaging.CroppedBitmap(source, new Int32Rect(cropX, cropY, cropSide, cropSide));

            // 2. 缩放到 128x128 做 3 遍 radius=9 深柔化高斯模糊（彻底化开人像/杂物轮廓成纯粹色域，配合深丝绒蒙版高级通透）
            const int size = 128;
            var scaled = new System.Windows.Media.Imaging.TransformedBitmap(cropped, new ScaleTransform(
                (double)size / Math.Max(1, cropped.PixelWidth),
                (double)size / Math.Max(1, cropped.PixelHeight)));
            var fmt = new System.Windows.Media.Imaging.FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int stride = size * 4;
            var buf = new byte[size * stride];
            var tmp = new byte[size * stride];
            fmt.CopyPixels(buf, stride, 0);

            const int r = 9;
            const int div = r * 2 + 1;
            for (int pass = 0; pass < 3; pass++)
            {
                // Horizontal pass
                for (int y = 0; y < size; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < size; x++)
                    {
                        int b = 0, g = 0, rr = 0;
                        for (int k = -r; k <= r; k++)
                        {
                            int sx = Math.Clamp(x + k, 0, size - 1) * 4;
                            b += buf[row + sx];
                            g += buf[row + sx + 1];
                            rr += buf[row + sx + 2];
                        }
                        int dst = row + x * 4;
                        tmp[dst] = (byte)(b / div);
                        tmp[dst + 1] = (byte)(g / div);
                        tmp[dst + 2] = (byte)(rr / div);
                        tmp[dst + 3] = 255;
                    }
                }
                // Vertical pass
                for (int x = 0; x < size; x++)
                {
                    int col = x * 4;
                    for (int y = 0; y < size; y++)
                    {
                        int b = 0, g = 0, rr = 0;
                        for (int k = -r; k <= r; k++)
                        {
                            int sy = Math.Clamp(y + k, 0, size - 1) * stride + col;
                            b += tmp[sy];
                            g += tmp[sy + 1];
                            rr += tmp[sy + 2];
                        }
                        int dst = y * stride + col;
                        buf[dst] = (byte)(b / div);
                        buf[dst + 1] = (byte)(g / div);
                        buf[dst + 2] = (byte)(rr / div);
                        buf[dst + 3] = 255;
                    }
                }
            }

            // 暗房色调映射：提纯色彩饱和度（1.55x）并压实灰白雾感（gamma 1.35），即使浅灰/纯白封面也能呈现深邃通透的暗调氛围
            for (int i = 0; i < buf.Length; i += 4)
            {
                double b = buf[i] / 255.0;
                double g = buf[i + 1] / 255.0;
                double rr = buf[i + 2] / 255.0;

                // Gamma 压暗中间灰雾，让暗部更沉稳、高光不发白发脏
                rr = Math.Pow(Math.Clamp(rr, 0, 1), 1.35);
                g = Math.Pow(Math.Clamp(g, 0, 1), 1.35);
                b = Math.Pow(Math.Clamp(b, 0, 1), 1.35);

                double lum = 0.299 * rr + 0.587 * g + 0.114 * b;
                const double sat = 1.55;
                rr = lum + (rr - lum) * sat;
                g = lum + (g - lum) * sat;
                b = lum + (b - lum) * sat;

                // 限制最高亮度避免浅色封面发灰发白
                double cap = lum > 0.52 ? (0.52 / lum) : 1.0;
                buf[i] = (byte)Math.Clamp(b * cap * 235.0, 8, 210);
                buf[i + 1] = (byte)Math.Clamp(g * cap * 235.0, 8, 210);
                buf[i + 2] = (byte)Math.Clamp(rr * cap * 235.0, 8, 210);
            }

            var wb = System.Windows.Media.Imaging.BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, buf, stride);
            wb.Freeze();
            return wb;
        }
        catch
        {
            return null;
        }
    }

    private void StartCoverRhythm()
    {
        if (_settings.UltraLowMemoryMode || (!_settings.EnableAmbientMotion && !_settings.EnableCoverRhythm && !_settings.EnableLyricsVisualizer))
        {
            ResetCoverRhythmVisuals();
            return;
        }

        if (LyricsMeshPrevImage.Source == null && _lastSoftMeshBitmap != null)
        {
            LyricsMeshPrevImage.Source = _lastSoftMeshBitmap;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = _lastSoftMeshBitmap;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = _lastSoftMeshBitmap;
        }

        _lastBeatTicks = Stopwatch.GetTimestamp();
        if (!_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = true;
            CompositionTarget.Rendering += OnCoverRhythmRendering;
        }
    }

    private void StopCoverRhythm()
    {
        if (_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = false;
            CompositionTarget.Rendering -= OnCoverRhythmRendering;
        }
        ResetCoverRhythmVisuals();
    }

    private void ResetCoverRhythmVisuals()
    {
        _beatEnvelope = 0;
        _beatEnergyAvg = 0;
        _beatPunch = 0;
        if (BigCoverBeatScale != null)
        {
            BigCoverBeatScale.ScaleX = 1.0;
            BigCoverBeatScale.ScaleY = 1.0;
        }
        if (BigCoverBeatRotate != null)
            BigCoverBeatRotate.Angle = 0.0;
        if (BigCoverAuraScale != null)
        {
            BigCoverAuraScale.ScaleX = 1.0;
            BigCoverAuraScale.ScaleY = 1.0;
        }
        ResetLyricsVisualizerBars();
        if (BigCoverAura != null)
            BigCoverAura.Opacity = 0.24;
        if (BigCoverSheen != null)
            BigCoverSheen.Opacity = 0.08;
        if (BigCoverSheenTranslate != null)
            BigCoverSheenTranslate.X = 0;
        string style = NormalizedLyricsBgStyle;
        bool isFluid = style == "FluidGlow";
        bool isCinematic = style == "CinematicCover";
        if (LyricsMeshPrevImage != null)
            LyricsMeshPrevImage.Opacity = isFluid ? 0.72 : (isCinematic ? 1.0 : 0.94);
        if (Mesh1Scale != null)
        {
            double s1 = isFluid ? 1.85 : (isCinematic ? 1.10 : 1.16);
            Mesh1Scale.ScaleX = s1;
            Mesh1Scale.ScaleY = s1;
        }
        if (Mesh1Rotate != null) Mesh1Rotate.Angle = 0;
        if (Mesh1Translate != null) { Mesh1Translate.X = 0; Mesh1Translate.Y = 0; }
        if (Mesh2Scale != null)
        {
            double s2 = isFluid ? 2.15 : 1.16;
            Mesh2Scale.ScaleX = s2;
            Mesh2Scale.ScaleY = s2;
        }
        if (Mesh2Rotate != null) Mesh2Rotate.Angle = isFluid ? 120 : 0;
        if (Blob1Scale != null) { Blob1Scale.ScaleX = 1.0; Blob1Scale.ScaleY = 1.0; }
        if (Blob2Scale != null) { Blob2Scale.ScaleX = 1.0; Blob2Scale.ScaleY = 1.0; }
        if (Blob3Scale != null) { Blob3Scale.ScaleX = 1.0; Blob3Scale.ScaleY = 1.0; }
        if (Blob4Scale != null) { Blob4Scale.ScaleX = 1.0; Blob4Scale.ScaleY = 1.0; }
    }

    private double _ambientAccumDt;

    private void OnCoverRhythmRendering(object? sender, EventArgs e)
    {
        if (!_isLyricsViewOpen || WindowState == WindowState.Minimized || _isInLowPowerBackground || _settings.UltraLowMemoryMode
            || (!_settings.EnableAmbientMotion && !_settings.EnableCoverRhythm && !_settings.EnableLyricsVisualizer))
        {
            StopCoverRhythm();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (now < _coverFocusAnimUntilTicks || now < _lyricScrollAnimUntilTicks)
            return;
        // 正在手动滚轮滑动歌词时，暂缓背景/海浪/封面每帧更新，避免抢占 WPF 唯一合成线程导致滚歌词掉帧
        if (LyricsScrollViewer != null && _globalSmoothScrolls.ContainsKey(LyricsScrollViewer))
            return;
        double rawDt = (now - _lastBeatTicks) / (double)Stopwatch.Frequency;
        // 背景流光、封面律动与海浪频谱随刷新率档位优雅缩放（30Hz 省电 / 60Hz 均衡 / 垂直同步与高刷平滑 60Hz）
        double maxRhythmHz = _settings.TargetFps switch
        {
            30 => 24.0,
            60 => 40.0,
            _ => 48.0
        };
        double minFrameInterval = 1.0 / maxRhythmHz;
        if (rawDt < minFrameInterval * 0.85)
            return;
        double dt = Math.Clamp(rawDt, 0.001, 0.05);
        _lastBeatTicks = now;

        // 暂停态下律动包络完全回落后自动挂起每帧回调（零空闲 CPU），点击播放立即无缝恢复
        if (!_player.IsPlaying && _beatEnvelope < 0.002 && _beatPunch < 0.002)
        {
            StopCoverRhythm();
            return;
        }

        double targetEnergy = 0.0;
        double targetPunch = 0.0;
        bool isAudible = _player.IsPlaying && !_player.IsMuted && _player.Volume > 0.005;

        bool hasFftFrame = false;
        if (isAudible)
        {
            _rhythmPhase += dt;
            // 直接使用 BASS 进程内 FFT 能量（0 跨进程 COM RPC，彻底消除 WASAPI AudioMeter 偶发阻塞 UI 线程）
            hasFftFrame = _player.TryGetSpectrum(_vizFftBuffer);
            if (hasFftFrame)
            {
                double sum = 0.0;
                for (int b = 1; b <= 24; b++)
                    sum += _vizFftBuffer[b];
                double level = Math.Pow(Math.Clamp((sum / 24.0) * 6.5, 0.0, 1.0), 0.78);
                _beatEnergyAvg += (level - _beatEnergyAvg) * (1.0 - Math.Exp(-3.2 * dt));
                double transient = Math.Max(0.0, level - _beatEnergyAvg * 0.92);
                targetEnergy = level;
                targetPunch = Math.Min(1.0, transient * 2.6);
            }
            else
            {
                targetEnergy = 0.25 + 0.18 * (0.5 + 0.5 * Math.Sin(_rhythmPhase * 2.4));
                targetPunch = 0.12 * Math.Pow(0.5 + 0.5 * Math.Sin(_rhythmPhase * 4.2), 3);
            }
        }

        // 帧率无关的指数平滑（60Hz / 120Hz / 144Hz 观感完全一致）
        double envRate = targetEnergy > _beatEnvelope ? 15.0 : 5.5;
        _beatEnvelope += (targetEnergy - _beatEnvelope) * (1.0 - Math.Exp(-envRate * dt));

        double punchRate = targetPunch > _beatPunch ? 22.0 : 7.5;
        _beatPunch += (targetPunch - _beatPunch) * (1.0 - Math.Exp(-punchRate * dt));

        if (_settings.EnableCoverRhythm)
        {
            // 柔和呼吸 + 节拍脉冲：静音时平滑回归静止，取消静音即刻恢复律动
            double breath = isAudible ? 0.0045 * Math.Sin(_rhythmPhase * 1.9) : 0.0;
            double coverScale = 1.0 + breath + _beatEnvelope * 0.018 + _beatPunch * 0.022;
            BigCoverBeatScale.ScaleX = coverScale;
            BigCoverBeatScale.ScaleY = coverScale;

            // 极轻微的律动浮摆（±0.42°），增加立体呼吸感而不眩晕
            double tilt = isAudible
                ? Math.Sin(_rhythmPhase * 1.35) * (0.22 + _beatEnvelope * 0.24)
                : 0.0;
            BigCoverBeatRotate.Angle = tilt;

            // 封面背光光晕随鼓点扩散与提亮（独立于 BigCoverContainer 外部，不破坏封面 BitmapCache）
            double auraScale = 0.98 + _beatEnvelope * 0.14 + _beatPunch * 0.12;
            BigCoverAuraScale.ScaleX = auraScale;
            BigCoverAuraScale.ScaleY = auraScale;
            BigCoverAura.Opacity = Math.Clamp(0.20 + _beatEnvelope * 0.42 + _beatPunch * 0.26, 0.16, 0.86);
        }

        if (_settings.EnableAmbientMotion)
        {
            // 动态背景漂移/旋流本身速度极缓，独立限频 30Hz 更新；配合 ImmersiveBackdropHost 0.35x 常驻 GPU 缓存，其余帧直接零重绘复用纹理
            _ambientAccumDt += dt;
            if (_ambientAccumDt >= (1.0 / 30.0))
            {
                double ambDt = _ambientAccumDt;
                _ambientAccumDt = 0;

                double flowSpeed = _player.IsPlaying
                    ? (0.35 + _beatEnvelope * 0.55)
                    : 0.08;
                _fluidPhase += ambDt * flowSpeed;

                if (NormalizedLyricsBgStyle == "CinematicCover")
                {
                    // Apple Music 高饱和流光氛围：缓慢柔和呼吸 + 轻盈漂移，绝不露边
                    double mesh1Scale = 1.10 + _beatEnvelope * 0.035 + 0.02 * Math.Sin(_fluidPhase * 0.55);
                    Mesh1Scale.ScaleX = mesh1Scale;
                    Mesh1Scale.ScaleY = mesh1Scale;
                    Mesh1Rotate.Angle = 0;
                    if (Mesh1Translate != null)
                    {
                        Mesh1Translate.X = Math.Sin(_fluidPhase * 0.38) * 18.0;
                        Mesh1Translate.Y = Math.Cos(_fluidPhase * 0.32) * 14.0;
                    }
                    LyricsMeshPrevImage.Opacity = 1.0;
                }
                else
                {
                    // 主色弥散：4 团封面主色调柔焦云团随音乐轻柔呼吸漂移
                    double b1 = 1.0 + _beatEnvelope * 0.14 + 0.06 * Math.Sin(_fluidPhase * 0.65);
                    double b2 = 1.0 + _beatEnvelope * 0.12 + 0.06 * Math.Cos(_fluidPhase * 0.52);
                    double b3 = 1.0 + _beatEnvelope * 0.10 + 0.05 * Math.Sin(_fluidPhase * 0.48 + 1.2);
                    double b4 = 1.0 + _beatEnvelope * 0.12 + 0.05 * Math.Cos(_fluidPhase * 0.58 + 2.1);
                    if (Blob1Scale != null) { Blob1Scale.ScaleX = b1; Blob1Scale.ScaleY = b1; }
                    if (Blob2Scale != null) { Blob2Scale.ScaleX = b2; Blob2Scale.ScaleY = b2; }
                    if (Blob3Scale != null) { Blob3Scale.ScaleX = b3; Blob3Scale.ScaleY = b3; }
                    if (Blob4Scale != null) { Blob4Scale.ScaleX = b4; Blob4Scale.ScaleY = b4; }
                }
            }
        }

        if (_settings.EnableLyricsVisualizer)
            UpdateLyricsVisualizerFrame(dt, hasFftFrame);
    }

    private const int WavePointCount = 28;
    private const double WaveCanvasW = 360.0;
    private const double WaveCanvasH = 54.0;
    private double[]? _waveFrontLevels;
    private double[]? _waveBackLevels;
    private readonly float[] _vizFftBuffer = new float[128];
    private double _wavePhase;
    private PolyQuadraticBezierSegment? _waveBackBezier;
    private LineSegment? _waveBackStartLine;
    private LineSegment? _waveBackEndLine;
    private PolyQuadraticBezierSegment? _waveFrontBezier;
    private LineSegment? _waveFrontStartLine;
    private LineSegment? _waveFrontEndLine;

    private static (LineSegment startLine, PolyQuadraticBezierSegment bezier, LineSegment endLine) EnsureWaveGeometry(System.Windows.Shapes.Path? path)
    {
        var startLine = new LineSegment(new Point(0, WaveCanvasH), isStroked: false);
        var pts = new PointCollection((WavePointCount - 1) * 2);
        for (int i = 0; i < (WavePointCount - 1) * 2; i++)
            pts.Add(new Point(0, WaveCanvasH));
        var bezier = new PolyQuadraticBezierSegment(pts, isStroked: false);
        var endLine = new LineSegment(new Point(WaveCanvasW, WaveCanvasH), isStroked: false);
        var closeLine = new LineSegment(new Point(WaveCanvasW, WaveCanvasH), isStroked: false);

        var fig = new PathFigure
        {
            StartPoint = new Point(0, WaveCanvasH),
            IsFilled = true,
            IsClosed = true
        };
        fig.Segments.Add(startLine);
        fig.Segments.Add(bezier);
        fig.Segments.Add(endLine);
        fig.Segments.Add(closeLine);

        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        if (path != null)
            path.Data = geom;
        return (startLine, bezier, endLine);
    }

    private void InitLyricsVisualizerBars()
    {
        if (_waveFrontLevels != null)
            return;

        _waveFrontLevels = new double[WavePointCount];
        _waveBackLevels = new double[WavePointCount];
        (_waveBackStartLine, _waveBackBezier, _waveBackEndLine) = EnsureWaveGeometry(LyricsWaveBackPath);
        (_waveFrontStartLine, _waveFrontBezier, _waveFrontEndLine) = EnsureWaveGeometry(LyricsWaveFrontPath);
        ResetLyricsVisualizerBars();
    }

    private void ResetLyricsVisualizerBars()
    {
        if (_waveFrontLevels == null || _waveBackLevels == null) return;
        for (int i = 0; i < WavePointCount; i++)
        {
            _waveFrontLevels[i] = 0.0;
            _waveBackLevels[i] = 0.0;
        }
        UpdateWaveGeometryInPlace(_waveBackStartLine, _waveBackBezier, _waveBackEndLine, _waveBackLevels, baseHeight: 3.5);
        UpdateWaveGeometryInPlace(_waveFrontStartLine, _waveFrontBezier, _waveFrontEndLine, _waveFrontLevels, baseHeight: 2.2);
    }

    private void UpdateLyricsVisualizerFrame(double dt, bool hasFft)
    {
        if (_waveFrontLevels == null || _waveBackLevels == null)
            return;

        _wavePhase += dt * (hasFft ? (1.35 + _beatEnvelope * 1.9) : 0.48);

        // 更柔和的液态惯性阻尼（彻底消除瞬时跳变与抖动感）
        double attack = 1.0 - Math.Exp(-6.8 * dt);
        double decay = 1.0 - Math.Exp(-3.2 * dt);

        // 先读取各节点目标高度（低中频驱动中央涌浪，高频驱动两侧微波，左右边缘正弦平滑收束）
        for (int i = 0; i < WavePointCount; i++)
        {
            double t = (double)i / (WavePointCount - 1); // 0..1
            double window = Math.Sin(Math.PI * t);       // 两端柔和归零，中间饱满
            window = Math.Pow(window, 0.78);

            double targetFront = 0.0;
            double targetBack = 0.0;

            if (hasFft)
            {
                // 对称频谱均值采样（用均值代替尖峰最大值，波形如丝绸般顺滑）
                double distFromCenter = Math.Abs(t * 2.0 - 1.0);
                int bin0 = Math.Clamp((int)(1 + Math.Pow(distFromCenter, 1.45) * 44), 1, 116);
                int bin1 = Math.Clamp(bin0 + 3, bin0, 122);
                double sum = 0.0;
                for (int b = bin0; b <= bin1; b++)
                    sum += _vizFftBuffer[b];
                double mag = sum / (bin1 - bin0 + 1);

                double energy = Math.Sqrt(Math.Clamp(mag * (2.6 + distFromCenter * 1.5), 0.0, 1.0));
                double swellFront = 0.58 + 0.42 * Math.Sin(_wavePhase * 1.25 + t * Math.PI * 2.8);
                double swellBack = 0.58 + 0.42 * Math.Cos(_wavePhase * 0.92 - t * Math.PI * 2.2 + 0.8);

                targetFront = (4.0 + energy * 26.0 * swellFront) * window;
                targetBack = (5.5 + energy * 33.0 * swellBack) * window;
            }
            else
            {
                // 暂停/静音时保持极轻柔连绵的丝滑微潮
                targetFront = (1.8 + 1.4 * Math.Sin(_wavePhase + t * Math.PI * 2.2)) * window;
                targetBack = (2.6 + 1.8 * Math.Cos(_wavePhase * 0.78 - t * Math.PI * 1.8)) * window;
            }

            double prevF = _waveFrontLevels[i];
            _waveFrontLevels[i] = prevF + (targetFront - prevF) * (targetFront > prevF ? attack : decay);

            double prevB = _waveBackLevels[i];
            _waveBackLevels[i] = prevB + (targetBack - prevB) * (targetBack > prevB ? attack * 0.75 : decay * 0.75);
        }

        // 3 遍空间高斯平滑（[1,2,1]/4），让整条海浪曲线达到液态丝绸级顺滑，绝无折角
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 1; i < WavePointCount - 1; i++)
            {
                _waveFrontLevels[i] = (_waveFrontLevels[i - 1] + _waveFrontLevels[i] * 2.0 + _waveFrontLevels[i + 1]) * 0.25;
                _waveBackLevels[i] = (_waveBackLevels[i - 1] + _waveBackLevels[i] * 2.0 + _waveBackLevels[i + 1]) * 0.25;
            }
        }

        UpdateWaveGeometryInPlace(_waveBackStartLine, _waveBackBezier, _waveBackEndLine, _waveBackLevels, baseHeight: 4.5);
        UpdateWaveGeometryInPlace(_waveFrontStartLine, _waveFrontBezier, _waveFrontEndLine, _waveFrontLevels, baseHeight: 2.8);
    }

    /// <summary>原地复用 PathGeometry 节点坐标（每帧 0 堆分配，彻底消除原先每秒新建 96 个 StreamGeometry 引发的周期性 GC 掉帧）。</summary>
    private static void UpdateWaveGeometryInPlace(
        LineSegment? startLine,
        PolyQuadraticBezierSegment? bezier,
        LineSegment? endLine,
        double[] levels,
        double baseHeight)
    {
        if (startLine == null || bezier == null || endLine == null) return;
        int n = levels.Length;
        double stepX = WaveCanvasW / (n - 1);
        var pts = bezier.Points;

        double y0 = Math.Clamp(WaveCanvasH - baseHeight - levels[0], 4.0, WaveCanvasH);
        startLine.Point = new Point(0, y0);

        for (int i = 0; i < n - 1; i++)
        {
            double x1 = i * stepX;
            double y1 = Math.Clamp(WaveCanvasH - baseHeight - levels[i], 4.0, WaveCanvasH);
            double x2 = (i + 1) * stepX;
            double y2 = Math.Clamp(WaveCanvasH - baseHeight - levels[i + 1], 4.0, WaveCanvasH);
            pts[i * 2] = new Point(x1, y1);
            pts[i * 2 + 1] = new Point((x1 + x2) * 0.5, (y1 + y2) * 0.5);
        }

        double yLast = Math.Clamp(WaveCanvasH - baseHeight - levels[n - 1], 4.0, WaveCanvasH);
        endLine.Point = new Point(WaveCanvasW, yLast);
    }

    #endregion

    #region Play Queue Drawer & Global Shortcuts

    private bool _isQueueOpen;

    private void QueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(!_isQueueOpen);
    }

    private void CloseQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueueOverlayBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueuePanel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void SetQueueOpen(bool open)
    {
        if (_isQueueOpen == open) return;
        _isQueueOpen = open;

        var ease = SharedEaseOutCubic;
        var dur = TimeSpan.FromMilliseconds(open ? 210 : 170);

        if (open)
        {
            if (_isSidebarDrawerOpen)
                SetSidebarDrawerOpen(false);

            RefreshQueueList();
            QueueOverlay.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
            QueueOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            var queueSlideIn = new DoubleAnimation(340, 0, dur) { EasingFunction = ease };
            queueSlideIn.Completed += (_, _) =>
            {
                if (_isQueueOpen)
                    UpdateGlassBackdropRects();
            };
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, queueSlideIn);
        }
        else
        {
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 340, dur) { EasingFunction = ease });
            var fadeOut = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
            fadeOut.Completed += (_, _) =>
            {
                if (!_isQueueOpen)
                    QueueOverlay.Visibility = Visibility.Collapsed;
            };
            QueueOverlay.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private void RefreshQueueList()
    {
        var queue = _player.Queue;
        QueueListBox.ItemsSource = null;
        QueueListBox.ItemsSource = queue;
        if (queue.Count > 0 && !string.IsNullOrWhiteSpace(_queueSourceName))
        {
            QueueSourceText.Text = $"来自：{_queueSourceName}";
            QueueSourceText.ToolTip = _queueSourceName;
            QueueSourceText.Visibility = Visibility.Visible;
        }
        else
        {
            QueueSourceText.Text = string.Empty;
            QueueSourceText.ToolTip = null;
            QueueSourceText.Visibility = Visibility.Collapsed;
        }
        QueueCountText.Text = $"共 {queue.Count} 首歌曲";

        if (_player.CurrentTrack is TrackItem current)
        {
            QueueListBox.SelectedItem = current;
            QueueListBox.ScrollIntoView(current);
        }
    }

    private async void QueueListBox_Click(object sender, MouseButtonEventArgs e)
    {
        if (QueueListBox.SelectedItem is TrackItem track &&
            (_player.CurrentTrack is not TrackItem current || track.Id != current.Id || track.Source != current.Source))
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private async void QueueListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (QueueListBox.SelectedItem is TrackItem track)
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        MarkUserActivity();

        if (e.ChangedButton != MouseButton.XButton1) return;
        if (_isLyricsViewOpen)
        {
            e.Handled = true;
            CloseLyricsView_Click(this, e);
        }
        else if (_detail != null && !_isQueueOpen && !_isSettingsOpen && LoginOverlay.Visibility != Visibility.Visible)
        {
            e.Handled = true;
            DetailBack_Click(this, e);
        }
    }

    private void HandleGlobalHotkeyAction(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.PlayPause:
                PlayPauseBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.NextTrack:
                NextBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.PrevTrack:
                PrevBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.VolumeUp:
                AdjustVolumeByDelta(+2);
                break;
            case HotkeyAction.VolumeDown:
                AdjustVolumeByDelta(-2);
                break;
        }
    }

    private void AdjustVolumeByDelta(int deltaPct)
    {
        if (_player.IsMuted && deltaPct > 0)
            _player.IsMuted = false;
        int curPct = (int)Math.Round(Math.Clamp(_player.Volume, 0.0, 1.0) * 100.0);
        int nextPct = Math.Clamp(curPct + deltaPct, 0, 100);
        double next = nextPct / 100.0;
        _syncingVolume = true;
        VolumeSlider.Value = next;
        if (BigVolumeSlider != null) BigVolumeSlider.Value = next;
        _player.Volume = next;
        UpdateMuteGlyph();
        _syncingVolume = false;
        if (!_isInLowPowerBackground)
            ShowTransientVolumeBadge();
        ScheduleSaveVolume();
    }

    private void ApplyGlobalHotkeys(bool showConflictToast)
    {
        if (_globalHotkeys == null) return;
        var failed = _globalHotkeys.ApplySettings(_settings);
        UpdateGlobalHotkeyVisuals();
        if (showConflictToast && failed.Count > 0)
            ShowToast($"被其他软件占用：{string.Join("、", failed)}（点击可自定义换键）");
    }

    private void UpdateGlobalHotkeyVisuals()
    {
        if (GlobalHotkeysPanel != null)
            GlobalHotkeysPanel.Visibility = _settings.EnableGlobalHotkeys ? Visibility.Visible : Visibility.Collapsed;

        var accent = ThemeBrush("ThemeAccentSoftBrush");
        var normalBg = ThemeBrush("ThemeSurfaceBrush");
        var normalFg = ThemeBrush("ThemeButtonText");

        void StyleBtn(Button? btn, HotkeyAction act, string combo)
        {
            if (btn == null) return;
            bool rec = _recordingHotkeyAction == act;
            bool conflict = !rec && _settings.EnableGlobalHotkeys && (_globalHotkeys?.IsFailed(act) == true);
            btn.Content = rec
                ? "请按下组合键... (Esc取消)"
                : (conflict ? $"{GlobalHotkeyService.FormatDisplay(combo)} · 被占用" : GlobalHotkeyService.FormatDisplay(combo));
            btn.Background = rec ? accent : normalBg;
            btn.Foreground = rec ? ThemeBrush("ThemeTextPrimary") : (conflict ? ThemeBrush("ThemeAccentBrush") : normalFg);
        }

        StyleBtn(HotkeyBtnPlayPause, HotkeyAction.PlayPause, _settings.HotkeyPlayPause);
        StyleBtn(HotkeyBtnNext, HotkeyAction.NextTrack, _settings.HotkeyNext);
        StyleBtn(HotkeyBtnPrev, HotkeyAction.PrevTrack, _settings.HotkeyPrev);
        StyleBtn(HotkeyBtnVolUp, HotkeyAction.VolumeUp, _settings.HotkeyVolUp);
        StyleBtn(HotkeyBtnVolDown, HotkeyAction.VolumeDown, _settings.HotkeyVolDown);
    }

    private void GlobalHotkeysToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _recordingHotkeyAction = null;
        _settings.EnableGlobalHotkeys = ChkGlobalHotkeys.IsChecked == true;
        UpdateGlobalHotkeyVisuals();
        AppSettingsService.Save(_settings);
        ApplyGlobalHotkeys(showConflictToast: true);
        if (_settings.EnableGlobalHotkeys)
            ShowToast("已开启全局快捷键（全屏游戏 / 托盘后台均可用）");
        else
            ShowToast("已关闭全局快捷键");
    }

    private void HotkeyRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag || !Enum.TryParse<HotkeyAction>(tag, out var act))
            return;

        if (_recordingHotkeyAction == act)
        {
            _recordingHotkeyAction = null;
            ApplyGlobalHotkeys(showConflictToast: false);
        }
        else
        {
            _recordingHotkeyAction = act;
            _globalHotkeys?.UnregisterAll(); // 录制期间暂解绑，避免旧热键拦截新输入
        }
        UpdateGlobalHotkeyVisuals();
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _recordingHotkeyAction = null;
        _settings.HotkeyPlayPause = "Ctrl+Shift+Space";
        _settings.HotkeyNext = "Ctrl+Shift+Right";
        _settings.HotkeyPrev = "Ctrl+Shift+Left";
        _settings.HotkeyVolUp = "Ctrl+Shift+Up";
        _settings.HotkeyVolDown = "Ctrl+Shift+Down";
        AppSettingsService.Save(_settings);
        UpdateGlobalHotkeyVisuals();
        ApplyGlobalHotkeys(showConflictToast: true);
        ShowToast("全局快捷键已恢复默认（Ctrl + Shift + 方向键/空格）");
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        MarkUserActivity();

        if (_recordingHotkeyAction is HotkeyAction recAction)
        {
            Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
            if (actualKey == Key.Escape)
            {
                _recordingHotkeyAction = null;
                UpdateGlobalHotkeyVisuals();
                ApplyGlobalHotkeys(showConflictToast: false);
                e.Handled = true;
                return;
            }

            var combo = GlobalHotkeyService.BuildComboString(Keyboard.Modifiers, actualKey);
            if (!string.IsNullOrEmpty(combo))
            {
                switch (recAction)
                {
                    case HotkeyAction.PlayPause: _settings.HotkeyPlayPause = combo; break;
                    case HotkeyAction.NextTrack: _settings.HotkeyNext = combo; break;
                    case HotkeyAction.PrevTrack: _settings.HotkeyPrev = combo; break;
                    case HotkeyAction.VolumeUp: _settings.HotkeyVolUp = combo; break;
                    case HotkeyAction.VolumeDown: _settings.HotkeyVolDown = combo; break;
                }
                _recordingHotkeyAction = null;
                AppSettingsService.Save(_settings);
                UpdateGlobalHotkeyVisuals();
                ApplyGlobalHotkeys(showConflictToast: true);
                ShowToast($"快捷键已设为 {GlobalHotkeyService.FormatDisplay(combo)}");
            }
            e.Handled = true;
            return;
        }

        // 输入框内打字时不拦截快捷键（Esc 除外）
        bool isTyping = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;

        if (e.Key == Key.Escape)
        {
            if (AddToPlaylistPopup.IsOpen)
            {
                AddToPlaylistPopup.IsOpen = false;
                AddToPlaylistPopup.PlacementTarget?.Focus();
                e.Handled = true;
                return;
            }
            if (ActionPopup.IsOpen)
            {
                ActionPopup.IsOpen = false;
                ActionPopup.PlacementTarget?.Focus();
                e.Handled = true;
                return;
            }
            if (LoginOverlay.Visibility == Visibility.Visible)
            {
                LoginClose_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                CloseSettings_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (_isQueueOpen)
            {
                SetQueueOpen(false);
                e.Handled = true;
                return;
            }
            if (_isLyricsViewOpen)
            {
                CloseLyricsView_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (_batchMode)
            {
                EndSelection();
                e.Handled = true;
                return;
            }
            return;
        }

        if (isTyping)
            return;

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        if (ctrl && e.Key == Key.A && TrackListView.IsVisible && !_isQueueOpen && !_isLyricsViewOpen &&
            SettingsOverlay.Visibility != Visibility.Visible && LoginOverlay.Visibility != Visibility.Visible)
        {
            _batchMode = true;
            TracksListBox.SelectAll();
            UpdateSelectionActions();
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Space:
                if (_player.CurrentTrack != null || _pendingResumeTrack != null)
                {
                    PlayPauseBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (ctrl)
                {
                    NextBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_player.CurrentTrack != null)
                {
                    SeekCurrentTrack(_player.Position + TimeSpan.FromSeconds(5));
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (ctrl)
                {
                    PrevBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_player.CurrentTrack != null)
                {
                    SeekCurrentTrack(_player.Position - TimeSpan.FromSeconds(5));
                    e.Handled = true;
                }
                break;

            case Key.Up when ctrl:
                VolumeSlider.Value = Math.Clamp(Math.Round(VolumeSlider.Value * 100.0) + 2.0, 0.0, 100.0) / 100.0;
                e.Handled = true;
                break;

            case Key.Down when ctrl:
                VolumeSlider.Value = Math.Clamp(Math.Round(VolumeSlider.Value * 100.0) - 2.0, 0.0, 100.0) / 100.0;
                e.Handled = true;
                break;
        }
    }

    private void StatsRankRow_Click(object sender, MouseButtonEventArgs e)
    {
    }

    private void CarouselScrollBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag)
            return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !double.TryParse(parts[1], out double delta))
            return;
        if (FindName(parts[0]) is not ScrollViewer sv)
            return;

        SmoothScrollHorizontal(sv, delta);
    }

    private readonly Dictionary<ScrollViewer, (double Current, double Target)> _globalSmoothScrolls = [];
    private bool _isGlobalSmoothHooked;
    private long _lastGlobalScrollTicks;

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        MarkUserActivity();

        // 音量区域 / Shift 横向滚轮由各自处理器接管，不抢占
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        if (e.OriginalSource is not DependencyObject origin)
            return;

        // 跳过音量滑杆区
        DependencyObject? cur = origin;
        while (cur != null)
        {
            if (cur is Slider)
                return;
            if (cur is FrameworkElement fe && fe.ToolTip is string tip && tip.Contains("音量"))
                return;
            cur = VisualTreeHelper.GetParent(cur);
        }

        // 仅处理指针所在区域内可纵向滚动的视图。
        ScrollViewer? targetSv = FindVerticalScrollViewer(origin);
        if (targetSv == null || targetSv.ScrollableHeight <= 0.5)
            return;

        // 歌词页手动滚轮时暂停自动居中 3.5 秒
        if (ReferenceEquals(targetSv, LyricsScrollViewer))
        {
            StopSmoothScroll();
            _manualScrollUntil = DateTime.UtcNow.AddSeconds(3.5);
        }

        double current = targetSv.VerticalOffset;
        double baseTarget = _globalSmoothScrolls.TryGetValue(targetSv, out var state) && Math.Abs(state.Current - current) < 8
            ? state.Target
            : current;

        double nextTarget = Math.Clamp(baseTarget - e.Delta * 0.92, 0.0, targetSv.ScrollableHeight);
        _globalSmoothScrolls[targetSv] = (current, nextTarget);

        if (!_isGlobalSmoothHooked)
        {
            _isGlobalSmoothHooked = true;
            _lastGlobalScrollTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnGlobalSmoothScrollRendering;
        }

        e.Handled = true;
    }

    private static ScrollViewer? FindVerticalScrollViewer(DependencyObject start)
    {
        DependencyObject? cur = start;
        while (cur != null)
        {
            if (cur is ScrollViewer sv &&
                sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                sv.ScrollableHeight > 0.5)
            {
                return sv;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private readonly List<ScrollViewer> _scrollActiveKeys = new(4);
    private readonly List<ScrollViewer> _scrollFinishedKeys = new(4);

    private void OnGlobalSmoothScrollRendering(object? sender, EventArgs e)
    {
        if (_globalSmoothScrolls.Count == 0)
        {
            _isGlobalSmoothHooked = false;
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _lastGlobalScrollTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
        _lastGlobalScrollTicks = now;

        // 帧率无关的指数惯性阻尼（60Hz / 120Hz / 144Hz 均为丝滑无极阻尼手感；复用缓冲列表，每帧零堆分配）
        double factor = 1.0 - Math.Exp(-13.5 * dt);
        _scrollActiveKeys.Clear();
        _scrollFinishedKeys.Clear();
        foreach (var key in _globalSmoothScrolls.Keys)
            _scrollActiveKeys.Add(key);

        for (int i = 0; i < _scrollActiveKeys.Count; i++)
        {
            var sv = _scrollActiveKeys[i];
            if (!_globalSmoothScrolls.TryGetValue(sv, out var state))
                continue;

            double target = Math.Clamp(state.Target, 0.0, sv.ScrollableHeight);
            double diff = target - state.Current;

            if (Math.Abs(diff) < 0.35 || !sv.IsVisible)
            {
                sv.ScrollToVerticalOffset(target);
                _scrollFinishedKeys.Add(sv);
            }
            else
            {
                double next = state.Current + diff * factor;
                sv.ScrollToVerticalOffset(next);
                _globalSmoothScrolls[sv] = (next, target);
            }
        }

        for (int i = 0; i < _scrollFinishedKeys.Count; i++)
            _globalSmoothScrolls.Remove(_scrollFinishedKeys[i]);

        if (_globalSmoothScrolls.Count == 0)
        {
            _isGlobalSmoothHooked = false;
            CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
        }
    }

    private void SmoothScrollHorizontal(ScrollViewer sv, double delta)
    {
        double start = sv.HorizontalOffset;
        double target = Math.Clamp(start + delta, 0, sv.ScrollableWidth);
        if (Math.Abs(target - start) < 1)
            return;

        long startTicks = Stopwatch.GetTimestamp();
        const double durationSec = 0.30;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            double elapsed = (Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency;
            double t = Math.Clamp(elapsed / durationSec, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // CubicEase Out
            sv.ScrollToHorizontalOffset(start + (target - start) * eased);
            if (t >= 1.0)
                CompositionTarget.Rendering -= handler;
        };
        CompositionTarget.Rendering += handler;
    }

    #endregion
}
