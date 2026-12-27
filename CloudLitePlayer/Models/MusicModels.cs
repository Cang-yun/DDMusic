using System.Text.Json;
using System.ComponentModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace CloudLitePlayer.Models;

public enum MusicSource
{
    Unknown = 0,
    Bilibili = 2,
    Script = 3,
    Local = 4
}

public enum PlayMode
{
    Sequential,
    SingleLoop,
    Shuffle,
    Heartbeat
}

public class ArtistRef
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public bool HasTrailingSeparator { get; set; }
}

/// <summary>听歌统计页里"最常听"的一行。</summary>
public class StatsRankRow
{
    public string Rank { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Artists { get; set; } = string.Empty;
    public string CountText { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public TrackItem? Track { get; set; }
}

/// <summary>听歌统计页里"好友日榜"的一行。</summary>
public class StatsFriendRow
{
    public string Rank { get; set; } = string.Empty;
    public string Nickname { get; set; } = string.Empty;
    public string DurationText { get; set; } = string.Empty;
}

public class TrackItem : INotifyPropertyChanged
{
    public long Id { get; set; }
    /// <summary>曲目来源；Id 与 ExternalId 都只在各自来源内唯一。</summary>
    public MusicSource Source { get; set; } = MusicSource.Unknown;
    public string ExternalId { get; set; } = string.Empty;
    public string ProviderId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public JsonElement? ProviderData { get; set; }
    public string? ResolverId { get; set; }
    private string? _issue;
    public string? UnavailableReason
    {
        get => _issue;
        set
        {
            if (value == _issue) return;
            _issue = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsUnavailable));
        }
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsUnavailable => !string.IsNullOrEmpty(_issue);
    public long BilibiliCid { get; set; }
    public int BilibiliPage { get; set; } = 1;
    public string OriginalTitle { get; set; } = "";
    public string Uploader { get; set; } = "";
    public string Name { get; set; } = string.Empty;
    private string _artists = string.Empty;
    public string Artists
    {
        get
        {
            if (Source != MusicSource.Script) return _artists;
            string decoded = WebUtility.HtmlDecode(_artists);
            bool ampersandSeparates = ProviderData is { ValueKind: JsonValueKind.Object } metadata &&
                metadata.TryGetProperty("lxSource", out var platform) &&
                platform.ValueKind == JsonValueKind.String && platform.ValueEquals("kw");
            if (decoded.Contains('\\'))
                decoded = Regex.Replace(decoded, @"\\+[uU]([0-9a-fA-F]{4})", match =>
                {
                    char value = (char)Convert.ToInt32(match.Groups[1].Value, 16);
                    return value == '&' ? "、" : char.IsControl(value) ? match.Value : value.ToString();
                });
            if (ampersandSeparates && decoded.Contains('&'))
                decoded = string.Join("、", decoded.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            return decoded;
        }
        set
        {
            _artists = value ?? string.Empty;
            _artistList = null;
        }
    }
    public long PrimaryArtistId { get; set; }
    public string PrimaryArtistName { get; set; } = string.Empty;

    private List<ArtistRef>? _artistList;
    public List<ArtistRef> ArtistList
    {
        get
        {
            if (_artistList is { Count: > 0 })
                return _artistList;
            // Fallback for older cached tracks without ArtistList
            string[] separators = Source == MusicSource.Script ? ["/", "、"] : ["/"];
            var parts = Artists.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _artistList = parts.Select((name, i) => new ArtistRef
            {
                Id = i == 0 ? PrimaryArtistId : 0,
                Name = name,
                HasTrailingSeparator = i < parts.Length - 1
            }).ToList();
            return _artistList;
        }
        set => _artistList = value;
    }

    public long AlbumId { get; set; }
    public string Album { get; set; } = string.Empty;
    internal const string LocalArtworkPrefix = "local-thumb:";
    private string _coverUrl = string.Empty;
    public string CoverUrl
    {
        // Old playlists/queues stored a hash referencing a full-size .art cache file.
        get => Source == MusicSource.Local && _coverUrl.StartsWith("local-cover:", StringComparison.Ordinal)
            ? LocalArtworkPrefix + "legacy|" + ExternalId : _coverUrl;
        set
        {
            if (_coverUrl != value)
            {
                _coverUrl = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThumbCoverUrl));
            }
        }
    }
    public string ThumbCoverUrl => Source == MusicSource.Bilibili && Uri.TryCreate(CoverUrl, UriKind.Absolute, out var cover)
        ? BilibiliCoverVariant(cover, "@96w.jpg") ?? CoverUrl : CoverUrl;

    internal static string? BilibiliCoverVariant(Uri cover, string resize)
    {
        if (cover.Scheme != Uri.UriSchemeHttps || !cover.IsDefaultPort || cover.UserInfo.Length != 0) return null;
        string host = cover.IdnHost;
        string path = cover.AbsolutePath;
        if ((!host.EndsWith(".hdslb.com", StringComparison.Ordinal) && !host.EndsWith(".biliimg.com", StringComparison.Ordinal)) ||
            !path.StartsWith("/bfs/", StringComparison.Ordinal)) return null;
        int suffix = path.IndexOf('@');
        string original = suffix < 0 ? path : path[..suffix];
        return new UriBuilder(cover) { Path = original + resize }.Uri.AbsoluteUri;
    }
    public long DurationMs { get; set; }
    public int Fee { get; set; }
    public int Index { get; set; }
    public string IndexText => Index > 0 ? Index.ToString("D2") : string.Empty;

    public string DurationText
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
    }

    public string VipBadge => Fee == 1 ? "VIP" : string.Empty;

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying != value)
            {
                _isPlaying = value;
                OnPropertyChanged();
            }
        }
    }

    private bool _isLiked;
    public bool IsLiked
    {
        get => _isLiked;
        set
        {
            if (_isLiked != value)
            {
                _isLiked = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class PlaylistItem : INotifyPropertyChanged
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>所属音源；侧边栏里的歌单按当前音源切换。</summary>
    public MusicSource Source { get; set; } = MusicSource.Unknown;
    public MusicSource CoverSource { get; init; } = MusicSource.Unknown;

    public string ExternalId { get; set; } = string.Empty;

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                OnPropertyChanged();
            }
        }
    }
    private string _coverUrl = string.Empty;
    public string CoverUrl
    {
        get => _coverUrl;
        set
        {
            if (_coverUrl != value)
            {
                _coverUrl = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThumbCoverUrl));
            }
        }
    }
    public string ThumbCoverUrl => CoverUrl;

    private int _trackCount;
    public int TrackCount
    {
        get => _trackCount;
        set
        {
            if (_trackCount != value)
            {
                _trackCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TrackCountText));
            }
        }
    }

    public virtual string TrackCountText => $"{TrackCount} 首";
    public long PlayCount { get; set; }
    public string PlayCountText => PlayCount switch
    {
        >= 100_000_000 => $"{PlayCount / 100_000_000.0:0.#}亿",
        >= 10_000 => $"{PlayCount / 10_000}万",
        > 0 => PlayCount.ToString(),
        _ => string.Empty
    };
    public string UpdateFrequency { get; set; } = string.Empty;
    public string CreatorName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsMine { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class UserProfile
{
    public long UserId { get; set; }
    public string Nickname { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
    public bool IsLoggedIn => UserId > 0;
}

public class LyricLine : INotifyPropertyChanged
{
    public bool IsTimed { get; init; } = true;
    public TimeSpan Time { get; set; }
    public string Text { get; set; } = string.Empty;
    public string Translation { get; set; } = string.Empty;
    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

    private bool _showTranslation = true;
    public bool ShowTranslation
    {
        get => _showTranslation;
        set
        {
            if (_showTranslation != value)
            {
                _showTranslation = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayTranslation));
            }
        }
    }

    public bool DisplayTranslation => _showTranslation && HasTranslation;

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                OnPropertyChanged();
            }
        }
    }

    private bool _isPast;
    public bool IsPast
    {
        get => _isPast;
        set
        {
            if (_isPast != value)
            {
                _isPast = value;
                OnPropertyChanged();
            }
        }
    }

    private double _blurRadius;
    public double BlurRadius
    {
        get => _blurRadius;
        set
        {
            if (Math.Abs(_blurRadius - value) > 0.01)
            {
                _blurRadius = value;
                OnPropertyChanged();
            }
        }
    }

    private double _lineOpacity = 0.45;
    public double LineOpacity
    {
        get => _lineOpacity;
        set
        {
            if (Math.Abs(_lineOpacity - value) > 0.01)
            {
                _lineOpacity = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class AlbumItem
{
    public long Id { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Unknown;
    public string ExternalId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ArtistName { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public int Size { get; set; }
    public long PublishTimeMs { get; set; }
    public string YearText => PublishTimeMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(PublishTimeMs).LocalDateTime.ToString("yyyy年")
        : string.Empty;
    public string DateText => PublishTimeMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(PublishTimeMs).LocalDateTime.ToString("yyyy年M月d日")
        : string.Empty;
}

public class ArtistSuggestion
{
    public long Id { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Unknown;
    public string ExternalId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
}

public class SearchSuggestResult
{
    public List<string> Keywords { get; set; } = [];
    public List<ArtistSuggestion> Artists { get; set; } = [];
    public List<TrackItem> Songs { get; set; } = [];
}

public class AmbientPalette
{
    public Color Primary { get; set; } = Color.FromRgb(58, 61, 66);
    public Color Secondary { get; set; } = Color.FromRgb(47, 50, 54);
    public Color Accent { get; set; } = Color.FromRgb(81, 85, 90);
    public Color DeepBase { get; set; } = Color.FromRgb(16, 17, 19);
}

