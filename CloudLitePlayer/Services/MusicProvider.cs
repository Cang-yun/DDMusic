using System.IO;
using System.Security.Cryptography;
using System.Text;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal interface IMusicProvider
{
    string Id { get; }
    string Name { get; }
    IReadOnlyList<QualityOption> Qualities { get; }
    bool CanSearch { get; }
    bool CanLoadPlaylist => false;
    bool CanSearchLyrics => false;
    bool CanDiscover => false;
    Task<IReadOnlyList<MusicChart>> GetChartsAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<MusicChart>>([]);
    Task<TrackPage> LoadChartAsync(string id, int page, CancellationToken ct) =>
        Task.FromResult(new TrackPage([], false));
    string QualityLabel(string id) => Qualities.FirstOrDefault(option => option.Id == id)?.Name ?? id;
    Task<IReadOnlyList<QualityOption>> GetDefaultQualitiesAsync(CancellationToken ct) => Task.FromResult(Qualities);
    Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct);
    Task<TrackPage> SearchAsync(string query, int page, CancellationToken ct);
    Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct);
    Task<TrackPage> LoadPlaylistAsync(string id, int page, CancellationToken ct) =>
        Task.FromResult(new TrackPage([], false));
    Task<LyricText?> GetLyricsAsync(TrackItem track, CancellationToken ct) =>
        Task.FromResult<LyricText?>(null);
    Task<IReadOnlyList<LyricCandidate>> SearchLyricsAsync(LyricQuery query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<LyricCandidate>>([]);
}

internal sealed record QualityOption(string Id, string Name, int? Priority = null, bool ManualOnly = false);
internal sealed record MusicChart(string Id, string Name);
internal sealed record TrackPage(List<TrackItem> Tracks, bool HasMore, string? Title = null, int? TotalPages = null);
internal sealed record MediaStream(string? Url, string? ActualQuality = null, string? Error = null,
    IReadOnlyDictionary<string, string>? Headers = null, DateTimeOffset? Expires = null,
    IReadOnlyList<string>? BackupUrls = null, bool BilibiliCdn = false, string? LxPlatform = null);

internal static class MediaIdentity
{
    public const string Bilibili = "bilibili";
    public const string Local = "local:files";
    public const string DefaultQuality = "auto";
    public static readonly bool IsInstalled = File.Exists(Path.Combine(AppContext.BaseDirectory, "installed.flag"));
    public static readonly string DataDirectory = IsInstalled ? Path.Combine(AppContext.BaseDirectory, "Data") : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppInfo.Id, "Sources");
    public static readonly string AudioCacheDirectory = IsInstalled ? Path.Combine(DataDirectory, "audio-cache") :
        Path.Combine(Path.GetTempPath(), AppInfo.Id + "Audio");

    // The queue and the native playback callbacks already use a numeric ID. Derive it from the full source identity.
    public static long ToQueueId(string provider, string item) =>
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\0" + item))) | long.MinValue;
}

internal sealed record LyricText(string Lyric, string? Translation = null, string? Source = null, string? WordLyric = null);
internal sealed record LyricQuery(string Title, string Artist, double DurationSeconds, string? Version = null);
internal sealed record LyricCandidate(string Title, string Artist, double DurationSeconds, LyricText Text,
    string Source, string? Version = null);
