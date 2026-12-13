using System.IO;
using System.Security.Cryptography;
using System.Text;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class LocalMusic
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".flac", ".wav", ".ogg", ".m4a", ".aac", ".wma", ".aif", ".aiff", ".mp2" };
    private static readonly string[] CoverNames = ["cover.jpg", "cover.png", "folder.jpg", "folder.png", "front.jpg"];
    private const int MaxCoverBytes = 12 * 1024 * 1024;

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

    public static async Task<LyricText?> SidecarAsync(TrackItem track, CancellationToken ct)
    {
        if (track.Source != MusicSource.Local || track.ProviderId != MediaIdentity.Local ||
            track.ItemId != ItemId(track.ExternalId)) return null;
        try
        {
            var file = new FileInfo(Path.ChangeExtension(track.ExternalId, ".lrc"));
            if (file.Exists && file.Length is > 0 and <= 2 * 1024 * 1024)
            {
                var lyric = new LyricText(await File.ReadAllTextAsync(file.FullName, ct), Source: "本地 LRC");
                if (LyricsMatcher.IsUsable(lyric)) return lyric;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
