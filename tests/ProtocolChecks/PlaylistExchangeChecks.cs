using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class PlaylistExchangeChecks
{
    public static async Task Run(Action<bool,string> check)
    {
        var root = Directory.CreateTempSubdirectory("DDMusic-Exchange-");
        try
        {
            string path = Path.Combine(root.FullName, "songs.json");
            string database = Path.Combine(root.FullName, "second.db");
            var local = new TrackItem { Source = MusicSource.Local, ProviderId = MediaIdentity.Local, ItemId = "computer-id",
                ExternalId = @"Z:\sensitive\something.flac", CoverUrl = "local-thumb:sensitive", Name = "轨迹", Artists = "歌手A / 歌手B",
                Album = "EP", DurationMs = 310000 };
            var song = new TrackItem { Source = MusicSource.Script, ProviderId = "device-script", ItemId = "provider-only",
                Name = "晴天", Artists = "歌手C", DurationMs = 246000, ProviderData = JsonSerializer.SerializeToElement(new { token = "secret" }) };
            var video = new SharedSong("分P标题", "UP", "合集", 143000,
                new("BV1AbCde1234", 5, 789, "原标题", "https://i0.hdslb.com/bfs/archive/test.jpg?token=secret")).ToTrack();
            using (var db = new LocalLibrary(Path.Combine(root.FullName, "first.db")))
            {
                long id = db.Create("通勤");
                db.Add(1, local);
                db.Add(id, video);
                db.Add(id, local);
                db.Add(id, song);
                db.SetPlaylistCover(id, local);
                db.SaveLyric(local, new("[00:00.00]手动", "translation", "local-path"), -245, true);
                db.SaveLyric(song, new("automatic-hidden"), 0, false);
                await db.Export(db.Playlists()).WriteAsync(path);
            }
            string json = await File.ReadAllTextAsync(path);
            check(!new[] { "sensitive","computer-id","device-script","provider-only","secret","local-path","automatic-hidden" }.Any(json.Contains),
                "portable JSON excludes paths, script identities, tokens and automatic lyrics");
            var file = await PlaylistFile.ReadAsync(path);
            var desired = file.Playlists[1].Tracks[1].ToTrack();
            var replacement = new TrackItem { Source = MusicSource.Script, ProviderId = "new", ItemId = "123", Name = "轨迹",
                Artists = "歌手B、歌手A", Album = "EP", DurationMs = 312000, CoverUrl = "https://example.org/cover.jpg" };
            check(SongIdentity.Match(desired, replacement) >= 95, "artist order and punctuation can differ across providers");
            replacement.Name += " (Live)";
            check(SongIdentity.Match(desired, replacement) == 0, "never silently replace with live performance");
            replacement.Name = "轨迹";
            replacement.DurationMs += 20000;
            check(SongIdentity.Match(desired, replacement) == 0, "wrong duration blocked");
            replacement.DurationMs = 312000;
            using (var db = new LocalLibrary(database))
            {
                var import = db.Import(file.Playlists, ImportPolicy.Merge);
                var tracks = db.Tracks(2);
                check(import.Added == 4 && import.Pending.Count == 2 && tracks[0].BilibiliCid == 789 &&
                    tracks[0].BilibiliPage == 5 && tracks[0].ItemId == video.ItemId && tracks[1].IsUnavailable,
                    "Bilibili part identity survives import and unmatched songs are retained");
                var repeat = db.Import(file.Playlists, ImportPolicy.Merge);
                check(repeat.Added == 0 && repeat.Skipped == 4, "merge deduplicates pending tracks");
                db.SetIssue(tracks[2], "失效");
                check(db.ReplaceTrack(tracks[1], replacement) == 2 && db.GetLyric(desired) == null,
                    "permanent repair in all lists removes old identity and lyric binding");
            }
            using (var db = new LocalLibrary(database))
            {
                var tracks = db.Tracks(2);
                check(tracks[1].ProviderId == "new" && tracks[2].UnavailableReason == "失效" &&
                    db.Tracks(1).Single().ProviderId == "new" && db.Playlists()[1].CoverUrl == replacement.CoverUrl &&
                    db.GetLyric(replacement) is { Bound: 1, OffsetMs: -245, Value.Translation: "translation" },
                    "repair persists order, cover, favorites, translation, offset and unresolved status after restart");
                db.SetIssue(tracks[2], null);
                check(!db.Tracks(2)[2].IsUnavailable, "successful playback clears persisted issue");
                db.ReplaceTrack(tracks[2], replacement);
                check(db.Tracks(2).Count == 2, "repair collision never duplicates a destination");
                var restore = db.Import(file.Playlists, ImportPolicy.Overwrite);
                check(restore.Added == 4 && db.Tracks(2).Count == 3 && db.Export(db.Playlists()).Playlists[1].CoverIndex == 1,
                    "overwrite restores playlist and selected cover before matching");
                db.Import(file.Playlists, ImportPolicy.New);
                check(db.Playlists().Count == 4, "new list mode creates distinct names");
                try { db.Import([new SharedPlaylist("rollback", []), new SharedPlaylist("invalid", [null!])], ImportPolicy.New); }
                catch (NullReferenceException) { }
                check(db.Playlists().Count == 4, "invalid batch rolls back all lists");
            }
            await File.WriteAllTextAsync(path, """{"version":1,"playlists":[{"name":"X","tracks":[{"title":"song","artist":"x","album":"","video":{"bvid":"file:///bad","page":1}}]}]}""");
            try { await PlaylistFile.ReadAsync(path); check(false, "reject malformed video IDs"); }
            catch (InvalidDataException) { check(true, "reject malformed video IDs"); }
        }
        finally { root.Delete(true); }
    }
}
