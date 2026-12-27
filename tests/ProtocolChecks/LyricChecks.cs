using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class LyricChecks
{
    private static void CheckDesktopTiming(Action<bool, string> check)
    {
        var kg = CatalogueLyrics.SplitKugouLines("[1200,900]<0,300,0>风<300,600,0>起\n[2600,900]第二行")!;
        var cached = System.Text.Json.JsonSerializer.Deserialize<LyricText>(System.Text.Json.JsonSerializer.Serialize(kg))!;
        var lines = LrcParser.Parse(cached.Lyric);
        foreach (var row in lines) row.Time += TimeSpan.FromMilliseconds(200);
        var desktop = DesktopWordTiming.Build(lines, cached.WordLyric, 200);
        check(desktop[0].Words is [{ Start: 0, Duration: 300 }, { Start: 300, Duration: 600 }] &&
              desktop[0].StartMs == 1400 && desktop[1].Words.Length == 0 &&
              lines[0].Text == "风起" && lines[0].Time.TotalMilliseconds == 1400,
            "KRC timing survives caching and manual offsets without changing playback lyrics");

        var kw = CatalogueLyrics.SplitKuwoLines("[kuwo:14]\n[00:01.00]<400,-400>第一<1400,-600>句\n[00:01.00]translation");
        var main = LrcParser.Parse(kw.Lyric, kw.Translation);
        var parsed = DesktopWordTiming.Build(main, kw.WordLyric, 0).Single();
        check(parsed is { Text: "第一句", Translation: "translation" } &&
              parsed.Words is [{ Index: 0, Length: 2, Start: 0, Duration: 200 }, { Index: 2, Start: 400, Duration: 500 }],
            "Kuwo LRCX units and translated lines are separated");
        check(DesktopWordTiming.Build(main, "[00:01.00]<0,200>另一句", 0)[0].Words.Length == 0 &&
              DesktopWordTiming.Build(main, "[00:01.00]<500,200>第一<10,80>句", 0)[0].Words.Length == 0 &&
              DesktopWordTiming.Build(main, null, 0)[0].Words.Length == 0,
            "plain, unrelated and out-of-order timestamps fall back to line highlighting");

        var enhanced = LrcParser.Parse("[00:01.00]<00:01.10>🌙<00:01.40>夜<00:02.00>");
        var inline = DesktopWordTiming.Build(enhanced, null, 0).Single();
        check(inline.Text == "🌙夜" && inline.Words is [{ Start: 100, Duration: 300, Length: 2 }, { Start: 400, Duration: 600 }] &&
              enhanced[0].Text.StartsWith("<00:01.10>"), "desktop reads enhanced LRC without rewriting the input");

        const string front = "[1250,900](1250,350,0)风(1600,550,0)起";
        const string trailing = "[1250,900]风(1250,350)起(1600,550)";
        const string mrc = "E2B1C586D06E673B2D68C2747FB2AC2C40EF031E2E07739F3600790ABB840B50" +
                           "489D3CA8129D4A6F57D740F7A0A6180746C445808C19214290CC7A655F1B520F";
        const string qrc = "F5261DF0E15252BB9D1A3675E38338DA496364008BE05D9D26C16B163CA47DE0" +
                           "30FF6397CEDB01524B76CC5D245C2AB2";
        using (var buffer = new MemoryStream(LyricCodecs.Qrc.Decode(qrc)))
        using (var zip = new System.IO.Compression.ZLibStream(buffer, System.IO.Compression.CompressionMode.Decompress))
        using (var reader = new StreamReader(zip))
            check(reader.ReadToEnd() == trailing && LyricCodecs.DecodeMrc(mrc) == trailing,
                "binary QRC and MRC fixtures decode to the same timestamped text");
        foreach (var (format, raw) in new[] { ("YRC", front), ("MRC", trailing), ("QRC", "<Lyric_1 LyricContent=\"" + trailing + "\"/>") })
        {
            var track = CatalogueLyrics.SplitAbsoluteLines(raw, format == "YRC", "[00:01.25]Wind")!;
            var display = LrcParser.Parse(track.Lyric, track.Translation);
            var timed = DesktopWordTiming.Build(display, track.WordLyric, 0).Single();
            check(timed.Text == "风起" && timed.Translation == "Wind" && display[0].Text == timed.Text &&
                timed.StartMs == 1250 && timed.Words is [{ Start: 0, Duration: 350 }, { Start: 350, Duration: 550 }] &&
                DesktopWordTiming.HasUsableWords(track), format + " normalized timestamps match plain text and translation");
        }
        check(!DesktopWordTiming.HasUsableWords(new("[00:01]风起", WordLyric: "[00:01]<0,1000>风起")) &&
              !DesktopWordTiming.HasUsableWords(new("[00:01]风起", WordLyric: "[00:01]<0,500>另<500,500>外")) &&
              !DesktopWordTiming.HasUsableWords(new("[00:01]风起", WordLyric: "[00:02]<0,500>风<500,500>起")) &&
              DesktopWordTiming.HasUsableWords(new("[00:01]<00:01.00>风<00:01.50>起<00:02.00>")),
            "only usable word timings for the same line and text can win automatic matching");
        var prior = AppSettingsService.DeserializeSettings("""
            {"DesktopLyricsOpacity":0.95,"DesktopLyrics":{"NormalColor":"#ECEEF0","ActiveColor":"#91DCD8"}}
            """);
        var custom = AppSettingsService.DeserializeSettings("""
            {"DesktopLyricsOpacity":0.8,"DesktopLyrics":{"NormalColor":"#AABBCC","ActiveColor":"#123456"}}
            """);
        check(prior.DesktopLyrics is { NormalColor:"#FFFFFF", ActiveColor:"#ECE6CD", ShadowColor:"#000000", ShadowOpacity: .18 } &&
              prior.DesktopLyricsOpacity == 1 && custom.DesktopLyrics is { NormalColor:"#AABBCC", ActiveColor:"#123456" } &&
              custom.DesktopLyricsOpacity == .8, "new desktop palette replaces previous defaults and keeps user colors");
        var previousFont = AppSettingsService.DeserializeSettings("""{"DesktopLyrics":{"Font":"Microsoft YaHei UI"}}""");
        var customFont = AppSettingsService.DeserializeSettings("""{"DesktopLyrics":{"Font":"SimSun"}}""");
        check(prior.DesktopLyrics.FontFamily == "Microsoft YaHei" && previousFont.DesktopLyrics.FontFamily == "Microsoft YaHei" &&
              customFont.DesktopLyrics.FontFamily == "SimSun", "migrate previous desktop font defaults without resetting custom families");
        previousFont.DesktopLyrics.FontFamily = "Microsoft YaHei UI";
        check(AppSettingsService.DeserializeSettings(System.Text.Json.JsonSerializer.Serialize(previousFont))
              .DesktopLyrics.FontFamily == "Microsoft YaHei UI", "explicit YaHei UI selections on new builds survive a restart");
    }

    private static async Task CheckLocalLyricsAsync(Action<bool, string> check, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("DDMusic-Lyrics-");
        try
        {
            string path = Path.Combine(folder.FullName, "local.wav");
            using (var wav = new BinaryWriter(File.Create(path)))
            {
                wav.Write("RIFF"u8); wav.Write(36 + 16000); wav.Write("WAVEfmt "u8); wav.Write(16);
                wav.Write((short)1); wav.Write((short)1); wav.Write(8000); wav.Write(16000);
                wav.Write((short)2); wav.Write((short)16); wav.Write("data"u8); wav.Write(16000);
                wav.Write(new byte[16000]);
            }
            void Tag(string text)
            {
                using var song = TagLib.File.Create(path);
                song.Tag.Lyrics = text;
                song.Save();
            }
            Tag("[00:00.35]内嵌");
            var track = LocalMusic.Scan(folder.FullName, null, ct).Single().Value.Track;
            using var library = new LocalLibrary(Path.Combine(folder.FullName, "test.db"));
            int requests = 0;
            Task<LocalLibrary.SavedLyric?> Load() => LyricsMatcher.ResolveAsync(track, library, () =>
            {
                requests++;
                return Task.FromResult<LyricText?>(new("[00:00]联网", Source: "测试源"));
            }, ct);

            library.SaveLyric(track, new("[00:00]旧缓存", Source: "旧源"), 0, false);
            var embedded = (await Load())?.Value;
            check(embedded?.Source == "内嵌歌词" && LrcParser.ForPlayback(embedded, 0).Single().Time.TotalMilliseconds == 350 &&
                requests == 0, "embedded synchronized lyrics beat an automatic online cache without searching");
            string sidecar = Path.ChangeExtension(path, ".lrc");
            File.WriteAllText(sidecar, "[00:00]外置");
            check((await Load())?.Value?.Source == "本地 LRC" && requests == 0, "a new sidecar takes priority over embedded lyrics");
            File.WriteAllText(sidecar, "[00:00]暂无歌词");
            Tag("第一行\n第二行");
            var plain = LrcParser.ForPlayback((await Load())?.Value, 0);
            check(plain is [{ Text: "第一行", IsTimed: false }, { Text: "第二行", IsTimed: false }] &&
                requests == 0, "plain embedded text is readable offline without invented timestamps");
            Tag("[00:00]暂无歌词");
            check((await Load())?.Value?.Source == "测试源" && requests == 1, "missing usable local lyrics triggers a search");
            check((await Load())?.Value?.Source == "测试源" && requests == 1, "a valid cached search avoids repeat requests");
            using (var song = TagLib.File.Create(path))
            {
                var tag = (TagLib.Id3v2.Tag)song.GetTag(TagLib.TagTypes.Id3v2, true);
                tag.AddFrame(new TagLib.Id3v2.SynchronisedLyricsFrame("", "eng", TagLib.Id3v2.SynchedTextType.Lyrics)
                {
                    Format = TagLib.Id3v2.TimestampFormat.AbsoluteMilliseconds,
                    Text = [new(250, "SYLT")]
                });
                song.Save();
            }
            check(LrcParser.ForPlayback((await Load())?.Value, 0) is [{ Text: "SYLT" } line] &&
                line.Time.TotalMilliseconds == 250 && requests == 1, "ID3 SYLT timestamps stay in milliseconds");
            library.SaveLyric(track, new("[00:00]手动", Source: "手动选择"), 200, true);
            check(await Load() is { Bound: 1, OffsetMs: 200, Value.Source: "手动选择" } && requests == 1,
                "explicit lyrics and timing adjustments override automatic local matches");
        }
        finally { folder.Delete(true); }
    }

    internal static async Task RunAsync(string[] args, Action<bool, string> check, CancellationToken ct)
    {
        await CheckLocalLyricsAsync(check, ct);
        CheckDesktopTiming(check);
        using var matcher = new LyricsMatcher();
        var video = new TrackItem
        {
            ProviderId = "bilibili", Source = MusicSource.Bilibili, ItemId = "test:1",
            Name = "【4K Hi-Res】陈奕迅《陀飞轮》高清", Artists = "视频上传者", DurationMs = 278000
        };
        var query = LyricsMatcher.Query(video);
        check(query.Title == "陀飞轮" && query.Artist == "陈奕迅", "Bilibili uses recording metadata instead of uploader or display tags");
        var soundtrack = new TrackItem { Source = MusicSource.Bilibili, ProviderId = "bilibili", ItemId = "test:2",
            Name = "《鸣潮 3.5 OST》秧秧幕间ED | 且听风吟", DurationMs = 268000 };
        check(LyricsMatcher.Query(soundtrack) is { Title: "且听风吟", Artist: "" },
            "Bilibili soundtrack labels do not replace the song title or get treated as the artist");
        var broken = new LyricSource("broken", "故障源", (_, _, _) => throw new IOException());
        var valid = new LyricSource("good", "可用源", (q, _, _) =>
            Task.FromResult<IReadOnlyList<LyricCandidate>>([
                new(q.Title, q.Artist, 278, new("无时间轴"), "ignored"),
                new(q.Title, q.Artist, 278, new("[00:00]暂无歌词"), "ignored"),
                new(q.Title, q.Artist, 278, new("[00:01]测试内容", "[00:01]译文"), "ignored"),
                new(q.Title, q.Artist, 278, new("[00:01]测试内容"), "ignored")
            ]));
        var rows = await matcher.SearchAsync(query, [broken, valid], ct);
        check(rows.Count == 1 && rows[0].Text is { Source: "可用源", Translation: "[00:01]译文" },
            "a failed source and duplicate, placeholder or untimed lyrics cannot mask valid results");
        var automatic = await matcher.FindAsync(video, null, [broken, valid], ct);
        check(automatic?.Source == "可用源", "a video without native lyrics receives a matching external source");
        var native = new Origin { Value = new("[00:01]原歌词") };
        check((await matcher.FindAsync(video, native, [valid], ct))?.Source == "原音源", "valid track-specific lyrics win");
        var timedText = new LyricText("[00:01]测试内容", WordLyric: "[00:01]<0,250>测试<250,300>内容");
        var timedSource = new LyricSource("timed", "逐字源", async (q, _, token) =>
        {
            await Task.Delay(20, token);
            return [new(q.Title, q.Artist, 278.2, new(timedText.Lyric), ""),
                    new(q.Title, q.Artist, 278.2, timedText, "")];
        });
        var selected = await matcher.FindAsync(video, native, [valid, timedSource], ct);
        check(selected?.Source == "逐字源" && selected.WordLyric != null,
            "native and fast ordinary matches do not suppress a later word-synced duplicate");
        check((await matcher.FindAsync(video, null, [valid, timedSource], ct))?.Source == "逐字源",
            "a precise plain match does not prematurely cancel a timed source");
        native.Value = timedText;
        bool searched = false;
        var unused = new LyricSource("unused", "unused", (_, _, _) => { searched = true; throw new IOException(); });
        check((await matcher.FindAsync(video, native, [unused], ct))?.Source == native.Name && !searched,
            "native word timings avoid unnecessary catalogue searches");
        var wrongVersion = rows[0] with { Text = timedText, Version = "Live" };
        check(LyricsMatcher.Select(query, [wrongVersion, rows[0]]) == rows[0].Text &&
              LyricsMatcher.Select(query, [wrongVersion with { Version = null, Artist = "乙" }, rows[0]]) == rows[0].Text,
            "word timing never overrides performer and recording constraints");
        native.Value = new("[00:00]暂无歌词");
        check((await matcher.FindAsync(video, native, [valid], ct))?.Source == "可用源", "unusable track-specific lyrics fall back to another source");
        var other = rows.Single() with { Artist = "另一歌手" };
        check(LyricsMatcher.Select(query with { Artist = "" }, [rows[0], other]) == null &&
              LyricsMatcher.Select(query, [other, rows[0] with { Version = "live" }, rows[0] with { DurationSeconds = 320 }]) == null,
            "ambiguous performers, mismatched versions and different durations are not auto-bound");
        var shortTitle = new TrackItem { ProviderId = "unavailable", ItemId = "1", Source = MusicSource.Script,
            Artists = "甲、乙", Name = "风", DurationMs = 278000 };
        check((await matcher.FindAsync(shortTitle, null, [valid], ct)) != null, "one-character titles can match");
        var path = Path.Combine(Path.GetTempPath(), $"DDMusic-lyrics-{Guid.NewGuid():N}.db");
        try
        {
            using (var library = new LocalLibrary(path))
            {
                library.SaveLyric(video, automatic!, 350, true);
                library.SaveLyric(video, new("[00:01]过期请求", Source: "旧源"), 0, false);
            }
            using var reopened = new LocalLibrary(path);
            check(reopened.GetLyric(video) is { Bound: 1, OffsetMs: 350, Value.Source: "可用源" }, "manual source survives restart and late automatic replies");
            reopened.SaveLyric(video, new("[00:01]自动", Source: "原音源"), 0, false, replaceBinding: true);
            check(reopened.GetLyric(video) is { Bound: 0, OffsetMs: 0, Value.Source: "原音源" }, "explicit rematch can restore automatic binding");
        }
        finally { File.Delete(path); }

        var bundle = Array.IndexOf(args, "--bundle");
        var registry = new ScriptRegistry(Path.Combine(Path.GetTempPath(), "DDMusic-LyricProviders-" + Guid.NewGuid()),
            bundle >= 0 ? (request, token) => ScriptHost.CallAsync(request, token, Path.GetFullPath(args[bundle + 1])) : ScriptHost.ExecuteAsync);
        var standalone = matcher.Sources(registry);
        check(standalone.Select(s => s.Name).ToHashSet().SetEquals(["酷我", "酷狗", "咪咕", "LRCLIB"]) && !registry.Providers().Any(),
            "four lyric sources available without installing a music source or changing the playback menu");
        registry.Plugins.Add(new ScriptPlugin("lx-check", "LX", "1", [], [], Lx: true, LxSources: ["kw","kg","wy","tx","mg","qs"]));
        var sources = matcher.Sources(registry);
        check(sources.Count == 6 && sources.Select(s => s.Id).Distinct().Count() == 6, "enabled LX catalogues extend the list without duplicates or link-only sources");
        if (!args.Contains("--lyrics-live")) return;
        foreach (var (platform, mid, info) in new (string, string, object)[] {
            ("wy", "1859245776", new { songmid = "1859245776" }),
            ("tx", "97773", new { songId = 97773 }),
            ("mg", "6005661HKP2", new { contentId = "600910000008063028" }) })
        {
            var item = new TrackItem { ItemId = mid, ProviderData = JsonSerializer.SerializeToElement(new { lxSource = platform, lxMusicInfo = info }) };
            var lyric = await CatalogueLyrics.GetAsync(item, ct);
            int count = lyric == null ? 0 : DesktopWordTiming.Build(LrcParser.Parse(lyric.Lyric), lyric.WordLyric, 0).Sum(line => line.Words.Length);
            check(count > 20 && DesktopWordTiming.HasUsableWords(lyric!), $"LIVE {platform} has {count} synchronized words");
        }
        var liveResults = await matcher.SearchAsync(query, sources, ct, completed: (source, rows) =>
            Console.WriteLine($"LIVE {source.Name} · {rows.Count} candidates · {rows.Count(r => DesktopWordTiming.HasUsableWords(r.Text))} timed · {rows.FirstOrDefault()?.DurationSeconds} s"));
        check(liveResults.Where(r => r.Title == query.Title && r.Artist.Contains(query.Artist) &&
                LrcParser.Parse(r.Text.Lyric).Count > 15).Select(r => r.Source).Distinct().Count() >= 2,
            "real recording has synchronized alternatives from multiple independent providers");
        var fallback = await matcher.FindAsync(video, null, standalone, ct);
        check(fallback != null && LrcParser.Parse(fallback.Lyric).Count > 15, $"LIVE standalone Bilibili fallback picked {fallback?.Source}");
        var albumTrack = new TrackItem { Source = MusicSource.Script, ProviderId = "original", ItemId = "621735399",
            Name = "且听风吟", Artists = "鸣潮先约电台、jixwang、云之泣", DurationMs = 268000 };
        var collaboration = await matcher.FindAsync(albumTrack, native, sources, ct);
        check(collaboration != null && LrcParser.Parse(collaboration.Lyric).Count > 20,
            $"LIVE 且听风吟 with unavailable original lyrics matched {collaboration?.Source}");
        var ost = await matcher.FindAsync(soundtrack, null, standalone, ct);
        check(ost != null && LrcParser.Parse(ost.Lyric).Count > 20,
            $"LIVE Bilibili soundtrack without singer matched {ost?.Source}");
    }

    private sealed class Origin : IMusicProvider
    {
        public LyricText? Value { get; set; }
        public string Id => "origin";
        public string Name => "原音源";
        public bool CanSearch => false;
        public IReadOnlyList<QualityOption> Qualities => [];
        public Task<LyricText?> GetLyricsAsync(TrackItem track, CancellationToken ct) => Task.FromResult(Value);
        public Task<TrackPage> SearchAsync(string query, int page, CancellationToken ct) => throw new NotSupportedException();
        public Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct) => throw new NotSupportedException();
    }
}
