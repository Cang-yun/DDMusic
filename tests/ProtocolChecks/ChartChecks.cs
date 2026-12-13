using System.IO;
using System.Text.Json;
using CloudLitePlayer.Services;

internal static class ChartChecks
{
    internal static async Task RunAsync(bool live, Action<bool, string> check, CancellationToken ct)
    {
        string[] platforms = ["kw", "kg", "wy", "tx", "mg"];
        using var stream = typeof(ScriptRegistry).Assembly.GetManifestResourceStream("DDMusic.LxCatalogue.js")!;
        string code = await new StreamReader(stream).ReadToEndAsync(ct);
        var fixture = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["kw"] = new { name = "热歌榜", num = 31, musiclist = new[] { new {
                id = "101", name = "榜单歌曲", artist = "甲\\u0026乙", album = "专辑", albumid = "7", song_duration = "180", formats = "ALFLAC|MP3H|MP3128"
            } } },
            ["kg"] = new { info = new { rankname = "TOP500" }, songs = new { total = 31, pagesize = 30, list = new[] { new Dictionary<string, object> {
                ["audio_id"] = 102, ["songname"] = "榜单歌曲", ["authors"] = new[] { new { author_name = "甲" }, new { author_name = "乙" } },
                ["hash"] = "BASE", ["320hash"] = "HIGH", ["sqhash"] = "LOSSLESS", ["hash_high"] = "HIRES", ["duration"] = 181,
                ["album_id"] = "8", ["album_audio_id"] = 900, ["album_sizable_cover"] = "https://imge.kugou.com/stdmusic/{size}/cover.jpg"
            } } } },
            ["wy"] = new { code = 200, result = new { name = "热歌榜", tracks = Enumerable.Range(1, 61).Select(i => new {
                id = i, name = "歌" + i, artists = new[] { new { name = "歌手" } }, duration = 180000,
                album = new { id = 9, name = "专辑", picUrl = "https://p1.music.126.net/cover.jpg" }, hMusic = new { bitrate = 320000 }
            }).ToArray() } },
            ["tx"] = new { toplist = new { code = 0, data = new { data = new { title = "热歌榜" }, songInfoList = Enumerable.Range(1, 61).Select(i => new {
                id = i, mid = "mid" + i, title = "歌" + i, interval = 180, singer = new[] { new { name = "歌手" } },
                album = new { mid = "album", name = "专辑" }, file = new { media_mid = "media" + i, size_flac = 6000, size_128mp3 = 1000 }
            }).ToArray() } } },
            ["mg"] = new { code = "000000", columnInfo = new { columnTitle = "尖叫热歌榜", contents = Enumerable.Range(1, 61).Select(i => new {
                objectInfo = new { songId = "song" + i, copyrightId = "copy" + i, songName = "歌" + i, length = "00:03:04", albumId = "album", album = "专辑",
                    artists = new[] { new { name = "歌手" } }, lrcUrl = "https://example.org/song.lrc",
                    albumImgs = new[] { new { imgSizeType = "01", img = "https://example.org/small.jpg" }, new { imgSizeType = "03", img = "https://example.org/large.jpg" } },
                    newRateFormats = new[] { new { formatType = "PQ" }, new { formatType = "ZQ" } }
                }
            }).ToArray() } }
        });
        foreach (string platform in platforms)
        {
            string mocked = "globalThis.host = { async request(url) { return { status:200, body: url.includes('pic.web') ? 'http://img1.kwcdn.kuwo.cn/star/albumcover/500/a.jpg' : "
                + fixture + "['" + platform + "'] }; } };\n" + code;
            var boards = await ScriptHost.ExecuteAsync(new(mocked, "getCharts", new[] { platform }), ct);
            string id = boards.Rows().First().Str("id");
            var page = await ScriptHost.ExecuteAsync(new(mocked, "getChart", new object[] { id, 1, platform }), ct);
            var first = page.Get("tracks").Rows().First();
            check(page.Bool("hasMore") && first.Get("data").Str("lxSource") == platform && first.Str("artwork").StartsWith("https://"),
                platform + " ranked feed preserves pagination, platform identity and artwork");
            var info = first.Get("data").Get("lxMusicInfo");
            if (platform == "kw") check(first.Str("artwork").StartsWith("https://img4.kuwo.cn/"), "legacy Kuwo chart pictures use the catalogue's working HTTPS artwork origin");
            check(info.Get("types").Rows().Any() && first.Number("duration") >= 180, platform + " chart metadata retains quality and duration");
            if (platform == "kg") check(info.Get("_types").Get("320k").Str("hash") == "HIGH" && info.Int("albumAudioId") == 900, "Kugou chart hashes survive for LX resolution");
            if (platform == "mg") check(info.Str("songmid") == "song1" && info.Str("copyrightId") == "copy1" && first.Get("data").Str("artworkHd").EndsWith("large.jpg"), "Migu chart retains distinct song/copyright IDs and original artwork");
            if (platform is "wy" or "tx" or "mg")
            {
                var second = await ScriptHost.ExecuteAsync(new(mocked, "getChart", new object[] { id, 2, platform }), ct);
                check(second.Get("tracks").Rows().First().Str("id") != first.Str("id") && second.Get("tracks").Rows().Count() == 30,
                    platform + " complete ranked feed pages without repeating its first songs");
            }
        }
        if (!live) return;
        var scratch = Directory.CreateTempSubdirectory("DDMusic-ChartChecks-");
        var registry = new ScriptRegistry(scratch.FullName, ScriptHost.ExecuteAsync);
        registry.Plugins.Add(new ScriptPlugin("charts", "图表验证", "1", [], [], Lx: true, LxSources: platforms));
        foreach (string platform in platforms)
        {
            var provider = registry.FindCatalogue(platform)!;
            var boards = await provider.GetChartsAsync(ct);
            foreach (var board in boards)
            {
                var page = await provider.LoadChartAsync(board.Id, 1, ct);
                check(page.Tracks.Count > 0 && page.Tracks.All(track => track.ProviderId == provider.Id && track.ProviderData.GetValueOrDefault().Str("lxSource") == platform),
                    $"LIVE {provider.Name}/{board.Name}: {page.Tracks.Count} ranked songs; first: {page.Tracks.FirstOrDefault()?.Name}");
            }
            var firstPage = await provider.LoadChartAsync(boards[0].Id, 1, ct);
            var nextPage = await provider.LoadChartAsync(boards[0].Id, 2, ct);
            check(!firstPage.HasMore || nextPage.Tracks.Count > 0 && !firstPage.Tracks.Select(t => t.ItemId).Intersect(nextPage.Tracks.Select(t => t.ItemId)).Any(),
                $"LIVE {provider.Name} chart pagination advances");
        }
        using var bili = new BilibiliApiClient();
        var videos = await bili.LoadChartAsync("music", 1, ct);
        var more = await bili.LoadChartAsync("music", 2, ct);
        check(videos.Tracks.Count == 30 && more.Tracks.Count > 0 && !videos.Tracks.Select(t => t.ItemId).Intersect(more.Tracks.Select(t => t.ItemId)).Any(),
            $"LIVE Bilibili music chart: {videos.Tracks.Count} videos and a distinct second page");
    }
}
