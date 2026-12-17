using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Only descriptive data crosses devices. Playback URLs, local paths and script arguments never do.
internal sealed record PlaylistFile(int Version, List<SharedPlaylist> Playlists)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static async Task<PlaylistFile> ReadAsync(string path)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > 64L * 1024 * 1024) throw new InvalidDataException("歌单文件超过 64 MB");
        var value = await JsonSerializer.DeserializeAsync<PlaylistFile>(file, Json);
        if (value is not { Version: 1, Playlists.Count: > 0 and <= 1000 })
            throw new InvalidDataException($"请选择{AppInfo.Name}导出的 JSON 歌单");
        int count = 0;
        foreach (var list in value.Playlists)
        {
            if (list?.Tracks == null || string.IsNullOrWhiteSpace(list.Name) || list.Name.Length > 256 ||
                list.CoverIndex < 0 || list.CoverIndex >= list.Tracks.Count || (count += list.Tracks.Count) > 50000)
                throw new InvalidDataException("歌单名称、歌曲数或封面位置无效");
            foreach (var song in list.Tracks)
                if (song == null || !song.Valid()) throw new InvalidDataException($"「{list.Name}」中有无效的歌曲信息");
        }
        return value;
    }

    internal async Task WriteAsync(string path)
    {
        string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = File.Open(staging, FileMode.CreateNew, FileAccess.Write))
                await JsonSerializer.SerializeAsync(file, this, Json);
            // Don't replace a user's existing backup with a file this version can't open.
            await ReadAsync(staging);
            File.Move(staging, path, true);
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }
}

internal sealed record SharedPlaylist(string Name, List<SharedSong> Tracks, int? CoverIndex = null);
internal sealed record SharedVideo(string Bvid, int Page, long Cid, string? Title, string? Cover);
internal sealed record SharedLyrics(string Text, string? Translation, int OffsetMs);
internal sealed record SharedSong(string Title, string Artist, string Album, long DurationMs,
    SharedVideo? Video = null, SharedLyrics? Lyrics = null)
{
    internal bool Valid() => !string.IsNullOrWhiteSpace(Title) && Title.Length <= 2048 &&
        Artist is { Length: <= 2048 } && Album is { Length: <= 2048 } && DurationMs is >= 0 and <= 604800000 &&
        (Video == null || Video.Bvid != null && Regex.IsMatch(Video.Bvid, @"\ABV[A-Za-z0-9]{10}\z") &&
            Video.Page is > 0 and <= 100000 && Video.Cid >= 0) &&
        (Lyrics == null || Lyrics.Text is { Length: > 0 and <= 2097152 } && Lyrics.Translation?.Length is not > 2097152);

    internal TrackItem ToTrack()
    {
        string provider = Video != null ? MediaIdentity.Bilibili : SongIdentity.Pending;
        string item = Video != null ? $"{Video.Bvid}:{Video.Page}" :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SongIdentity.Metadata(Title, Artist, Album, DurationMs))));
        string cover = "";
        if (Video != null && Uri.TryCreate(Video.Cover, UriKind.Absolute, out var uri))
            cover = TrackItem.BilibiliCoverVariant(uri, "") ?? "";
        return new()
        {
            ProviderId = provider, ItemId = item, Id = MediaIdentity.ToQueueId(provider, item),
            Name = Title, Artists = Artist, Album = Album, DurationMs = DurationMs,
            Source = Video == null ? MusicSource.Unknown : MusicSource.Bilibili,
            BilibiliPage = Video?.Page ?? 1, BilibiliCid = Video?.Cid ?? 0, ExternalId = Video?.Bvid ?? "",
            OriginalTitle = Video?.Title ?? "", Uploader = Video == null ? "" : Artist, CoverUrl = cover,
            UnavailableReason = Video == null ? "待匹配音源" : null
        };
    }
}

internal enum ImportPolicy { Merge, New, Overwrite }
internal sealed record ImportResult(List<long> Ids, List<TrackItem> Pending, int Added, int Skipped);

internal sealed partial class LocalLibrary
{
    public PlaylistFile Export(IEnumerable<PlaylistItem> selection)
    {
        var output = new List<SharedPlaylist>();
        foreach (var list in selection)
        {
            var songs = new List<SharedSong>();
            int? cover = null;
            var key = list is MusicFolder folder ? MediaIdentity.Local + ":" + folder.CoverTrack?.ItemId :
                Database.ExecuteScalar<string>("SELECT provider||':'||item FROM playlist_cover WHERE playlist_id=?", list.Id);
            foreach (var track in list is MusicFolder local ? local.Tracks : Tracks(list.Id))
            {
                if (key == track.ProviderId + ":" + track.ItemId) cover = songs.Count;
                var video = track.Source == MusicSource.Bilibili
                    ? new SharedVideo(track.ExternalId, track.BilibiliPage, track.BilibiliCid, track.OriginalTitle,
                        Uri.TryCreate(track.CoverUrl, UriKind.Absolute, out var url) && TrackItem.BilibiliCoverVariant(url, "") is { } safe
                            ? new Uri(safe).GetLeftPart(UriPartial.Path) : null) : null;
                var lyric = GetLyric(track) is { Bound: 1, Value: { } bound } saved
                    ? new SharedLyrics(bound.Lyric, bound.Translation, saved.OffsetMs) : null;
                songs.Add(new(track.Name, track.Artists, track.Album, track.DurationMs, video, lyric));
            }
            output.Add(new(list.Name, songs, cover));
        }
        return new(1, output);
    }

    public ImportResult Import(IEnumerable<SharedPlaylist> selection, ImportPolicy policy,
        IReadOnlyDictionary<string, TrackItem>? verifiedLocal = null)
    {
        List<long> ids = [];
        Dictionary<string, TrackItem> pending = [];
        int added = 0, skipped = 0;
        Database.RunInTransaction(() =>
        {
            var existing = Playlists();
            var used = new HashSet<long>();
            foreach (var list in selection)
            {
                string name = list.Name.Trim();
                var target = existing.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && !used.Contains(p.Id));
                if (policy == ImportPolicy.New || target == null)
                {
                    string unique = name;
                    for (int n = 2; existing.Any(p => string.Equals(p.Name, unique, StringComparison.OrdinalIgnoreCase)); n++)
                        unique = $"{name} ({n})";
                    Database.Execute("INSERT INTO playlist(name) VALUES(?)", unique);
                    target = new PlaylistItem { Id = Database.ExecuteScalar<long>("SELECT last_insert_rowid()"), Name = unique };
                    existing.Add(target);
                }
                long id = target.Id;
                ids.Add(id);
                used.Add(id);
                if (policy == ImportPolicy.Overwrite) Database.Execute("DELETE FROM playlist_track WHERE playlist_id=?", id);
                var known = Tracks(id).GroupBy(SongIdentity.Key).ToDictionary(g => g.Key, g => g.First());
                int position = Database.ExecuteScalar<int>("SELECT COALESCE(MAX(position),0) FROM playlist_track WHERE playlist_id=?", id);
                for (int i = 0; i < list.Tracks.Count; i++)
                {
                    var song = list.Tracks[i];
                    var track = song.ToTrack();
                    var key = SongIdentity.Key(track);
                    if (track.ProviderId == SongIdentity.Pending && verifiedLocal?.TryGetValue(track.ItemId, out var local) == true)
                    {
                        track = local;
                        key = SongIdentity.Key(track);
                    }
                    if (known.TryGetValue(key, out var previous))
                    {
                        track = previous;
                        skipped++;
                    }
                    else
                    {
                        Database.Execute("INSERT INTO playlist_track(playlist_id,provider,item,track,position) VALUES(?,?,?,?,?)",
                            id, track.ProviderId, track.ItemId, JsonSerializer.Serialize(track), ++position);
                        known.Add(key, track);
                        added++;
                    }
                    if (track.ProviderId == SongIdentity.Pending) pending[track.ItemId] = track;
                    if (song.Lyrics is { } lyric && (policy == ImportPolicy.Overwrite || GetLyric(track)?.Bound != 1))
                        SaveLyric(track, new(lyric.Text, lyric.Translation, "手动绑定"), lyric.OffsetMs, true);
                    if (list.CoverIndex == i)
                        Database.Execute("INSERT OR IGNORE INTO playlist_cover(playlist_id,provider,item) VALUES(?,?,?)", id, track.ProviderId, track.ItemId);
                }
            }
        });
        return new(ids, pending.Values.ToList(), added, skipped);
    }

    public void SetIssue(TrackItem track, string? reason)
    {
        Database.Execute("UPDATE playlist_track SET track=json_set(track,'$.UnavailableReason',?) WHERE provider=? AND item=?",
            reason, track.ProviderId, track.ItemId);
        track.UnavailableReason = reason;
    }

    // Move the foreign-key dependent cover before removing the old identity. A destination
    // already in the playlist is merged, never duplicated. No history of old sources is kept.
    public int ReplaceTrack(TrackItem old, TrackItem replacement) => ReplaceTracks([(old, replacement)])[0];

    public int[] ReplaceTracks(IReadOnlyList<(TrackItem Old, TrackItem Next)> changes)
    {
        int[] counts = new int[changes.Count];
        Database.RunInTransaction(() =>
        {
            for (int i = 0; i < changes.Count; i++)
                counts[i] = Replace(changes[i].Old, changes[i].Next);
        });
        return counts;

        int Replace(TrackItem old, TrackItem replacement)
        {
            replacement.UnavailableReason = null;
            string payload = JsonSerializer.Serialize(replacement);
            if (SongIdentity.Same(old, replacement))
                return Database.Execute("UPDATE playlist_track SET track=? WHERE provider=? AND item=?", payload, old.ProviderId, old.ItemId);
            Database.Execute("""
                INSERT OR IGNORE INTO playlist_track(playlist_id,provider,item,track,position)
                SELECT playlist_id,?,?,?,position FROM playlist_track WHERE provider=? AND item=?
                """, replacement.ProviderId, replacement.ItemId, payload, old.ProviderId, old.ItemId);
            Database.Execute("UPDATE playlist_cover SET provider=?,item=? WHERE provider=? AND item=?",
                replacement.ProviderId, replacement.ItemId, old.ProviderId, old.ItemId);
            int changed = Database.Execute("DELETE FROM playlist_track WHERE provider=? AND item=?", old.ProviderId, old.ItemId);
            if (changed == 0) return 0;
            Database.Execute("UPDATE playlist_track SET track=? WHERE provider=? AND item=?", payload, replacement.ProviderId, replacement.ItemId);
            if (GetLyric(old) is { Bound: 1, Value: { } lyric } saved)
                SaveLyric(replacement, lyric, saved.OffsetMs, true);
            Database.Execute("DELETE FROM lyric WHERE provider=? AND item=?", old.ProviderId, old.ItemId);
            return changed;
        }
    }
}
