using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public class AppSettings
{
    public static string CurrentAppVersion => AppInfo.Version;
    public bool CheckUpdatesAtStartup { get; set; } = true;
    public string IgnoredUpdateVersion { get; set; } = "";

    public string LastSeenVersion { get; set; } = string.Empty;
    // "CinematicCover"（流光氛围）或 "DominantBlur"（主色纯晕）
    public string LyricsBackgroundStyle { get; set; } = "CinematicCover";
    // 全局液态毛玻璃画质档位："Off"（关 - 极速） / "Standard"（标准 - 默认） / "High"（强 - 实时液态折射）
    public string GlassIntensity { get; set; } = "Standard";
    public bool GlassQualityUserCustomized { get; set; } = false;
    public bool EnableAmbientMotion { get; set; } = true;
    public bool IsSidebarCollapsed { get; set; } = false;
    public bool PlaylistNewestFirst { get; set; }
    public bool EnableCoverRhythm { get; set; } = false;
    public bool EnableLyricsVisualizer { get; set; } = true;
    public bool EnableLyricBlur { get; set; } = true;
    public bool AutoHideImmersiveControls { get; set; } = true;
    public bool AutoHideOnLyricsPage { get; set; } = true;
    public bool AutoHideOnCoverFocusPage { get; set; } = true;
    public bool UltraLowMemoryMode { get; set; } = false;
    // 0 = 垂直同步（自动匹配显示器原生刷新率），或固定档位 30 / 60 / 120
    public int TargetFps { get; set; } = 0;
    public int CoverCacheLimitMB { get; set; } = 500;
    public int PauseFadeMs { get; set; } = 650;
    public bool SkipFailedTracks { get; set; } = true;
    public bool RepairFailedTracks { get; set; } = true;
    public bool EnableGlobalHotkeys { get; set; } = false;
    public string HotkeyPlayPause { get; set; } = "Ctrl+Shift+Space";
    public string HotkeyNext { get; set; } = "Ctrl+Shift+Right";
    public string HotkeyPrev { get; set; } = "Ctrl+Shift+Left";
    public string HotkeyVolUp { get; set; } = "Ctrl+Shift+Up";
    public string HotkeyVolDown { get; set; } = "Ctrl+Shift+Down";
    public double Volume { get; set; } = 0.75;
    public bool IsMuted { get; set; } = false;
    public SavedTrackSnapshot? LastTrack { get; set; }
    public double LastPositionSeconds { get; set; } = 0;
    public int LastPlayMode { get; set; } = 0;
    public Dictionary<string, string> SourceQualities { get; set; } = new(StringComparer.Ordinal);
    public string BrowseProvider { get; set; } = MediaIdentity.Bilibili;
    // Read the old preference once when normalizing a multi-source index.
    [JsonPropertyName("ActiveLxResolverId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyResolverId { get; set; }
    public bool ShowLyricsTranslation { get; set; } = true;

    // 桌面歌词独立保存显示选项；沿用旧键以保留已有窗口位置和锁定状态。
    public bool? DesktopLyricsOnMinimize { get; set; }
    // 鼠标穿透模式（开启后悬停不显示任何按钮/背板，鼠标直接穿透点击底层应用）
    public bool DesktopLyricsClickThrough { get; set; } = false;
    // Immersive / Classic / Vertical
    public DesktopLyricOptions DesktopLyrics { get; set; } = new();
    public string DesktopLyricsStyle { get; set; } = "Immersive";
    public double DesktopLyricsFontSize { get; set; } = 26.0;
    public double DesktopLyricsImmersiveFontSize { get; set; } = 24.0;
    public double DesktopLyricsOpacity { get; set; } = 1;
    public double DesktopLyricsWidth { get; set; } = 740.0;
    public double DesktopLyricsHeight { get; set; } = 152.0;
    public double DesktopLyricsImmersiveWidth { get; set; } = 460.0;
    public double DesktopLyricsImmersiveHeight { get; set; } = 360.0;
    public double? DesktopLyricsLeft { get; set; }
    public double? DesktopLyricsTop { get; set; }
}

/// <summary>用于持久化“上次播放曲目”的精简快照（JSON 体积 < 400B）。</summary>
public class SavedTrackSnapshot
{
    public long Id { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Unknown;
    public string ExternalId { get; set; } = string.Empty;
    public string ProviderId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public JsonElement? ProviderData { get; set; }
    public string? ResolverId { get; set; }
    public long BilibiliCid { get; set; }
    public int BilibiliPage { get; set; } = 1;
    public string OriginalTitle { get; set; } = "";
    public string Uploader { get; set; } = "";
    public string Name { get; set; } = string.Empty;
    public string Artists { get; set; } = string.Empty;
    public long PrimaryArtistId { get; set; }
    public string PrimaryArtistName { get; set; } = string.Empty;
    public long AlbumId { get; set; }
    public string Album { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int Fee { get; set; }

    public static SavedTrackSnapshot FromTrack(TrackItem t) => new()
    {
        Id = t.Id,
        Source = t.Source,
        ExternalId = t.ExternalId,
        ProviderId = t.ProviderId,
        ItemId = t.ItemId,
        ProviderData = t.ProviderData,
        ResolverId = t.ResolverId,
        BilibiliCid = t.BilibiliCid,
        BilibiliPage = t.BilibiliPage,
        OriginalTitle = t.OriginalTitle,
        Uploader = t.Uploader,
        Name = t.Name,
        Artists = t.Artists,
        PrimaryArtistId = t.PrimaryArtistId,
        PrimaryArtistName = t.PrimaryArtistName,
        AlbumId = t.AlbumId,
        Album = t.Album,
        CoverUrl = t.CoverUrl,
        DurationMs = t.DurationMs,
        Fee = t.Fee
    };

    public TrackItem ToTrackItem() => new()
    {
        Id = Id,
        Source = Source,
        ExternalId = ExternalId,
        ProviderId = ProviderId,
        ItemId = ItemId,
        ProviderData = ProviderData,
        ResolverId = ResolverId,
        BilibiliCid = BilibiliCid,
        BilibiliPage = BilibiliPage,
        OriginalTitle = OriginalTitle,
        Uploader = Uploader,
        Name = Name,
        Artists = Artists,
        PrimaryArtistId = PrimaryArtistId,
        PrimaryArtistName = PrimaryArtistName,
        AlbumId = AlbumId,
        Album = Album,
        CoverUrl = CoverUrl,
        DurationMs = DurationMs,
        Fee = Fee
    };
}

public class SavedQueueSnapshot
{
    public string SourceName { get; set; } = string.Empty;
    public List<SavedTrackSnapshot> Tracks { get; set; } = [];
}

public static class AppSettingsService
{
    private static readonly string SettingsPath = Path.Combine(
        MediaIdentity.DataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return DeserializeSettings(json);
            }
        }
        catch { }
        return new AppSettings();
    }

    internal static AppSettings DeserializeSettings(string json)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        settings.DesktopLyrics ??= new();
        // Only migrate untouched defaults from before the shadow editor was introduced.
        if (!json.Contains("\"ShadowColor\"", StringComparison.Ordinal) &&
            settings.DesktopLyrics is { NormalColor: "#ECEEF0" or DesktopLyricOptions.DefaultText,
                                        ActiveColor: "#91DCD8" or DesktopLyricOptions.DefaultHighlight })
        {
            settings.DesktopLyrics.NormalColor = DesktopLyricOptions.DefaultText;
            settings.DesktopLyrics.ActiveColor = DesktopLyricOptions.DefaultHighlight;
            if (settings.DesktopLyricsOpacity == .95) settings.DesktopLyricsOpacity = 1;
        }
        return settings;
    }

    private static readonly object _saveLock = new();

    public static void Save(AppSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings);
            lock (_saveLock)
            {
                var dir = Path.GetDirectoryName(SettingsPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(SettingsPath, json);
            }
        }
        catch { }
    }

    public static void SaveAsync(AppSettings settings)
    {
        try
        {
            string json = JsonSerializer.Serialize(settings);
            _ = Task.Run(() =>
            {
                try
                {
                    lock (_saveLock)
                    {
                        var dir = Path.GetDirectoryName(SettingsPath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);
                        File.WriteAllText(SettingsPath, json);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    private static readonly string LastQueuePath = Path.Combine(
        MediaIdentity.DataDirectory, "last_queue.json");

    public static void SaveLastQueue(string sourceName, IReadOnlyList<TrackItem> queue, long activeTrackId)
    {
        try
        {
            if (queue == null || queue.Count == 0) return;

            // 超大歌单（如数千首红心）围绕当前播放位截取最多 500 首，读写仅需几毫秒且保留前后数百首连播
            const int maxSaved = 500;
            int start = 0;
            int count = queue.Count;
            if (count > maxSaved)
            {
                int idx = -1;
                for (int i = 0; i < queue.Count; i++)
                {
                    if (queue[i].Id == activeTrackId) { idx = i; break; }
                }
                if (idx < 0) idx = 0;
                start = Math.Clamp(idx - 100, 0, Math.Max(0, count - maxSaved));
                count = maxSaved;
            }

            var list = new List<SavedTrackSnapshot>(count);
            for (int i = start; i < start + count; i++)
                list.Add(SavedTrackSnapshot.FromTrack(queue[i]));

            var payload = new SavedQueueSnapshot
            {
                SourceName = sourceName ?? string.Empty,
                Tracks = list
            };

            var dir = Path.GetDirectoryName(LastQueuePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(LastQueuePath, JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    public static (string SourceName, List<TrackItem> Tracks) LoadLastQueue()
    {
        try
        {
            if (!File.Exists(LastQueuePath))
                return (string.Empty, []);
            var json = File.ReadAllText(LastQueuePath);
            var payload = JsonSerializer.Deserialize<SavedQueueSnapshot>(json);
            if (payload?.Tracks == null || payload.Tracks.Count == 0)
                return (string.Empty, []);
            return (payload.SourceName ?? string.Empty, payload.Tracks.Select(t => t.ToTrackItem()).ToList());
        }
        catch
        {
            return (string.Empty, []);
        }
    }

    /// <summary>通过 Win32 EnumDisplaySettings 读取主显示器真实物理刷新率（Hz），用于真正意义上的垂直同步。</summary>
    public static int GetMonitorRefreshRate()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(null, -1, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 480)
                return (int)dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }

    /// <summary>获取窗口当前所在显示器的工作区物理像素矩形（rcWork，自动适配多屏不同分辨率与任务栏位置）。</summary>
    public static bool TryGetMonitorWorkAreaPixels(IntPtr hwnd, out int left, out int top, out int width, out int height)
    {
        left = top = width = height = 0;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, 2);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    left = mi.rcWork.Left;
                    top = mi.rcWork.Top;
                    width = mi.rcWork.Right - mi.rcWork.Left;
                    height = mi.rcWork.Bottom - mi.rcWork.Top;
                    return width > 0 && height > 0;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>极轻量获取窗口当前所在显示器句柄（仅 1 次 ~0.5μs 句柄查询，用于拖动时快速短路零开销）。</summary>
    public static IntPtr GetMonitorHandleForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        try { return MonitorFromWindow(hwnd, 2); } catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// 根据显示器句柄读取该屏幕的真实物理刷新率（Hz），仅在跨屏瞬间调用一次。
    /// </summary>
    public static int GetMonitorRefreshRateForHandle(IntPtr monitorHandle)
    {
        if (monitorHandle != IntPtr.Zero)
        {
            try
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(monitorHandle, ref mi) && !string.IsNullOrEmpty(mi.szDevice))
                {
                    var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                    if (EnumDisplaySettingsW(mi.szDevice, -1, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 480)
                        return (int)dm.dmDisplayFrequency;
                }
            }
            catch { }
        }
        return GetMonitorRefreshRate();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);
}
