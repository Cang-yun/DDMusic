using System.IO;
using System.Security.Cryptography;
using System.Text;
using CloudLitePlayer.Models;
using TagLib.Id3v2;

namespace CloudLitePlayer.Services;

internal static class LocalMusic
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".ogg", ".m4a", ".aac", ".wma", ".aif", ".aiff", ".mp2" };
    private static readonly string[] CoverNames = ["cover.jpg", "cover.png", "folder.jpg", "folder.png", "front.jpg"];
    private const int MaxCoverBytes = 12 * 1024 * 1024;
    private const int MaxLyricLength = 2 * 1024 * 1024;
    internal const string SidecarSource = "本地 LRC";
    internal const string EmbeddedSource = "内嵌歌词";

    internal sealed record Entry(string Version, TrackItem Track);

    public static bool IsAudio(string path) => Extensions.Contains(Path.GetExtension(path));

    private static string ItemId(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    public static PlaybackResolution Resolve(TrackItem track, PlaybackCacheKey key)
    {
        string path = track.ExternalId;
        if (track.Source != MusicSource.Local || track.ProviderId != MediaIdentity.Local ||
            !Path.IsPathFullyQualified(path) || !IsAudio(path) || track.ItemId != ItemId(path) || !File.Exists(path))
            return new(key, null, Error: $"找不到《{track.Name}》，请检查文件位置或重新扫描");
        // The original stays outside the download cache and its cleanup lifecycle.
        return new(key, path);
    }

    public static Dictionary<string, Entry> Scan(string root,
        IReadOnlyDictionary<string, Entry>? previous, CancellationToken ct)
    {
        var files = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var covers = new Dictionary<string, FileInfo?>(StringComparer.OrdinalIgnoreCase);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
        };
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException();
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsAudio(file.Name) || file.Length == 0) continue;
            string path = file.FullName;
            if (file.DirectoryName is not { } directory) continue;
            if (!covers.TryGetValue(directory, out var cover))
                covers[directory] = cover = FolderCover(directory);
            string version = $"{file.LastWriteTimeUtc.Ticks}-{file.Length}-{cover?.LastWriteTimeUtc.Ticks}-{cover?.Length}";
            if (previous != null && previous.TryGetValue(path, out var old) && old.Version == version &&
                path == old.Track.ExternalId)
            {
                files[path] = old;
                continue;
            }
            var track = ReadTrack(path, version, cover);
            if (track == null) continue;
            files[path] = new(version, track);
        }
        return files;
    }

    private static TrackItem? ReadTrack(string path, string version, FileInfo? folderCover)
    {
        string item = ItemId(path);
        string[] parts = Path.GetFileNameWithoutExtension(path).Split(" - ", 2, StringSplitOptions.TrimEntries);
        var track = new TrackItem
        {
            Source = MusicSource.Local, ProviderId = MediaIdentity.Local, ItemId = item, ExternalId = path,
            Id = MediaIdentity.ToQueueId(MediaIdentity.Local, item), Name = parts[^1],
            Artists = parts.Length == 2 ? parts[0] : ""
        };
        try
        {
            using var audio = TagLib.File.Create(path, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy);
            var tag = audio.Tag;
            if (!string.IsNullOrWhiteSpace(tag.Title)) track.Name = tag.Title.Trim();
            var artists = tag.Performers.Length > 0 ? tag.Performers : tag.AlbumArtists;
            if (artists.Length > 0) track.Artists = string.Join(" / ", artists.Where(s => !string.IsNullOrWhiteSpace(s)));
            track.Album = tag.Album?.Trim() ?? "";
            track.DurationMs = Math.Max(0, (long)audio.Properties.Duration.TotalMilliseconds);
            if (tag.Pictures.Length > 0)
                track.CoverUrl = TrackItem.LocalArtworkPrefix + version + "|" + path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        // Some BASS formats have no tag reader. A damaged tag must not abort the entire folder.
        catch (Exception error) when (error is not OutOfMemoryException) { }
        if (track.CoverUrl.Length == 0 && folderCover != null)
            track.CoverUrl = TrackItem.LocalArtworkPrefix + $"folder-{folderCover.LastWriteTimeUtc.Ticks}-{folderCover.Length}|" + folderCover.FullName;
        return track;
    }

    internal static bool IsCoverFile(string path) => CoverNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

    private static FileInfo? FolderCover(string directory)
    {
        foreach (var name in CoverNames)
        {
            try
            {
                var cover = new FileInfo(Path.Combine(directory, name));
                if (cover.Exists && cover.Length is > 0 and <= MaxCoverBytes && !cover.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return cover;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    // Called only on worker threads, never during a directory scan. Playback uses the audio
    // path even when the snapshot predates the current artwork or the disk cache was cleared.
    internal static byte[]? ReadArtwork(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        if (IsAudio(path))
        {
            try
            {
                using var audio = TagLib.File.Create(path, TagLib.ReadStyle.PictureLazy);
                var pictures = audio.Tag.Pictures;
                var picture = pictures.FirstOrDefault(p => p.Type == TagLib.PictureType.FrontCover) ?? pictures.FirstOrDefault();
                if (picture?.Data is { Count: > 0 and <= MaxCoverBytes } data) return data.Data;
            }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }
        else if (!IsCoverFile(path)) return null;
        var cover = FolderCover(Path.GetDirectoryName(path)!);
        return cover == null ? null : File.ReadAllBytes(cover.FullName);
    }

    internal static async Task<LyricText?> ReadLyricsAsync(TrackItem track, CancellationToken ct)
    {
        if (track.Source != MusicSource.Local || track.ProviderId != MediaIdentity.Local ||
            !Path.IsPathFullyQualified(track.ExternalId) || !IsAudio(track.ExternalId) ||
            track.ItemId != ItemId(track.ExternalId)) return null;
        ct.ThrowIfCancellationRequested();
        if (await SidecarAsync(track, ct) is { } sidecar) return sidecar;
        return await Task.Run(() => ReadEmbeddedLyrics(track.ExternalId), ct);
    }

    private static async Task<LyricText?> SidecarAsync(TrackItem track, CancellationToken ct)
    {
        try
        {
            var file = new FileInfo(Path.ChangeExtension(track.ExternalId, ".lrc"));
            if (file.Exists && file.Length is > 0 and <= MaxLyricLength)
            {
                var lyric = new LyricText(await File.ReadAllTextAsync(file.FullName, ct), Source: SidecarSource);
                if (LyricsMatcher.IsUsable(lyric)) return lyric;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static LyricText? ReadEmbeddedLyrics(string path)
    {
        try
        {
            using var audio = TagLib.File.Create(path, TagLib.ReadStyle.PictureLazy);
            LyricText? plain = null;
            foreach (var raw in EmbeddedTexts(audio))
            {
                if (raw is not { Length: > 0 and <= MaxLyricLength }) continue;
                string text = raw.Trim().TrimStart('\uFEFF');
                var lyric = new LyricText(text, Source: EmbeddedSource);
                if (LyricsMatcher.IsUsable(lyric)) return lyric;
                if (plain == null && LyricsMatcher.IsPlainText(text)) plain = lyric;
            }
            return plain;
        }
        // A decoder may support audio formats or damaged files that TagLib cannot read.
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    private static IEnumerable<string?> EmbeddedTexts(TagLib.File audio)
    {
        // Standard lyric tags include ID3 USLT, Vorbis LYRICS and MP4 lyrics.
        yield return audio.Tag.Lyrics;
        if (audio.GetTag(TagLib.TagTypes.Xiph) is TagLib.Ogg.XiphComment tags)
        {
            yield return tags.GetFirstField("SYNCEDLYRICS");
            yield return tags.GetFirstField("UNSYNCEDLYRICS");
        }
        if (audio.GetTag(TagLib.TagTypes.Id3v2) is not TagLib.Id3v2.Tag id3) yield break;
        foreach (var frame in id3.GetFrames<SynchronisedLyricsFrame>())
        {
            if (frame.Type != SynchedTextType.Lyrics || frame.Format != TimestampFormat.AbsoluteMilliseconds) continue;
            var lrc = new StringBuilder();
            foreach (var part in frame.Text)
            {
                if (part.Time is < 0 or >= 6000000 || string.IsNullOrWhiteSpace(part.Text)) continue;
                if (part.Text.Length + lrc.Length + 16 > MaxLyricLength) break;
                lrc.Append($"[{part.Time / 60000:00}:{part.Time / 1000 % 60:00}.{part.Time % 1000:000}]")
                   .AppendLine(part.Text.Trim());
            }
            yield return lrc.ToString();
        }
        foreach (var frame in id3.GetFrames<UnsynchronisedLyricsFrame>())
            if (frame.Text != audio.Tag.Lyrics) yield return frame.Text;
    }
}
