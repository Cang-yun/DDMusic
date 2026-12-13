using System.Text;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class SongIdentity
{
    public const string Pending = "pending:match";
    public static bool Same(TrackItem a, TrackItem b) => a.ProviderId == b.ProviderId && a.ItemId == b.ItemId;
    public static string Key(TrackItem t) => t.Source == MusicSource.Bilibili ? "bv:" + t.ItemId :
        Metadata(t.Name, t.Artists, t.Album, t.DurationMs);
    public static string Metadata(string title, string artist, string album, long duration) =>
        string.Join('\u001f', Clean(title), Artists(artist), Clean(album), duration.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string Clean(string value) => string.Concat(value.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit)).ToLowerInvariant();
    private static string Artists(string value) => string.Join("/", value.Split(['、','/','&',',','，',';','；'],
        StringSplitOptions.RemoveEmptyEntries).Select(Clean).Where(s => s.Length > 0).Distinct().Order(StringComparer.Ordinal));
    internal static string Title(string value) => Clean(Regex.Replace(value, @"[（(【\[][^）)】\]]{0,80}(?:主题曲|片尾曲|插曲|片头曲)[）)】\]]", ""));
    private static readonly string[] Versions = ["live", "现场", "伴奏", "纯音乐", "翻唱", "演唱会", "合唱", "remix", "cover", "dj", "radioedit", "混音", "加速", "降调", "instrumental", "acoustic", "demo", "karaoke", "remaster", "不插电"];

    // Never permanently substitute a different performance, or rely on a title-only match.
    public static int Match(TrackItem want, TrackItem candidate)
    {
        if (want.Source == MusicSource.Bilibili || candidate.Source == MusicSource.Bilibili)
            return Same(want, candidate) ? 100 : 0;
        string title = Title(want.Name), artist = Artists(want.Artists);
        if (title.Length == 0 || artist.Length == 0 || Title(candidate.Name) != title || Artists(candidate.Artists) != artist) return 0;
        string album = Clean(want.Album), otherAlbum = Clean(candidate.Album);
        bool sameAlbum = album.Length > 0 && album == otherAlbum;
        if (album.Length > 0 && otherAlbum.Length > 0 &&
            Versions.Any(v => (title + album).Contains(v) != (title + otherAlbum).Contains(v))) return 0;
        if (want.DurationMs <= 0 || candidate.DurationMs <= 0) return sameAlbum ? 95 : 0;
        long delta = Math.Abs(want.DurationMs - candidate.DurationMs);
        return delta <= 5000 ? 95 + (sameAlbum ? 3 : 0) + (delta <= 1000 ? 2 : 0) : 0;
    }
}
