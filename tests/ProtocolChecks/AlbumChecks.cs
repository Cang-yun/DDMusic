using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class AlbumChecks
{
    internal static async Task RunAsync(bool live, Action<bool, string> check, CancellationToken ct)
    {
        string root = Directory.CreateTempSubdirectory("DDMusic-AlbumTest-").FullName;
        try
        {
            if (live)
            {
                var catalogue = new AlbumCatalogue(new ScriptRegistry(root, ScriptHost.ExecuteAsync).AlbumCatalogue);
                var hits = await catalogue.SearchAsync("七里香 周杰伦", 1, ct);
                check(hits.Page.Tracks.Count > 0 && hits.Page.TotalPages > 1, "QQ query returns album ids and a page count");
                var pageTwo = await catalogue.SearchAsync("七里香 周杰伦", 2, ct);
                check(pageTwo.Page.Tracks.Count > 0 && hits.Page.Tracks[0].ItemId != pageTwo.Page.Tracks[0].ItemId, "QQ page two has different tracks");
                var selected = hits.Albums.First(a => a.Mid == "003DFRzD192KKD");
                var result = await catalogue.LoadAsync(selected, ct);
                check(result.Tracks.Count == 10 && result.Tracks[0].Name == "我的地盘" &&
                    result.Tracks[1].Name == "七里香" && result.Tracks[^1].Name == "止战之殇", "QQ album matches total and release order");
                var other = await catalogue.LoadAsync(new("001rovrt1tUywT", "万声弥新", ""), ct);
                check(other.Tracks.Count == 50 && other.Tracks.Any(t => t.Name == "且听风吟"), "QQ soundtrack includes songs with multiple artists");
                return;
            }
            var pagesOnly = new ScriptRegistry(root, (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                totalPages = 2, tracks = new[] { new { id = "1", title = "曲目", artist = "歌手" } }
            }))).AlbumCatalogue;
            check((await pagesOnly.SearchAsync("曲目", 1, ct)) is { HasMore: true, TotalPages: 2 } &&
                !(await pagesOnly.SearchAsync("曲目", 2, ct)).HasMore, "plugins may supply totalPages without hasMore");
            var offsets = new List<int>();
            bool broken = false;
            var scripts = new ScriptRegistry(root, (request, token) =>
            {
                token.ThrowIfCancellationRequested();
                var args = (object[])request.Arguments!;
                int offset = (int)args[1];
                offsets.Add(offset);
                int[] ids = offset == 0 || broken ? [2, 1] : [3];
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    tracks = ids.Select(i => new
                    {
                        id = i.ToString(), title = "曲目" + i, album = "专辑", artist = "歌手", duration = 120,
                        data = new { lxSource = "tx", lxMusicInfo = new { albumMid = "mid" }, albumIndex = i, albumDisc = 1 }
                    }), total = 3
                }));
            });
            var service = new AlbumCatalogue(scripts.AlbumCatalogue);
            var album = await service.LoadAsync(new("mid", "专辑", "歌手"), ct);
            check(offsets.SequenceEqual([0, 2]) && album.Tracks.Select(t => t.ItemId).SequenceEqual(["1", "2", "3"]),
                "album uses server offsets and returns disc/track order");
            var rows = album.Tracks.Select(AlbumCatalogue.ForMatching).ToList();
            check(scripts.FindCatalogue("tx") == null && rows.All(t => t.ProviderId == SongIdentity.Pending &&
                AlbumCatalogue.Mid(t) == "mid" && !t.IsUnavailable), "metadata does not enable QQ playback");
            check(AlbumCatalogue.Exact(rows[1], album.Tracks)?.Mid == "mid", "exact matching verifies title, artist and album");
            var alternate = new TrackItem { Name = rows[1].Name, Album = rows[1].Album, Artists = rows[1].Artists,
                DurationMs = rows[1].DurationMs, ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "tx", lxMusicInfo = new { albumMid = "alt" } }) };
            check(AlbumCatalogue.Exact(rows[1], [..album.Tracks, alternate]) == null, "ambiguous releases require a choice");
            using var db = new LocalLibrary(Path.Combine(root, "test.db"));
            var saved = db.AddTracks(null, "新建专辑", rows);
            check(saved.Added.Count == 3 && db.Tracks(saved.Id).Select(t => t.Name).SequenceEqual(rows.Select(t => t.Name)),
                "multi-add creates an ordered playlist");
            db.ReplaceTrack(rows[0], album.Tracks[0]);
            check(db.AddTracks(saved.Id, "新建专辑", rows).Added.Count == 0 && db.Tracks(saved.Id).Count == 3,
                "repeated imports deduplicate even after matching");
            broken = true;
            try { await service.LoadAsync(album.Album, ct); throw new Exception("accepted an incomplete release"); }
            catch (InvalidDataException) { check(true, "partial or repeated album pages are rejected"); }
        }
        finally { Directory.Delete(root, true); }
    }
}
