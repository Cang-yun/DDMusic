using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class LyricChecks
{
    internal static async Task RunAsync(string[] args, Action<bool, string> check, CancellationToken ct)
    {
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
        var liveResults = await matcher.SearchAsync(query, sources, ct, completed: (source, rows) =>
            Console.WriteLine($"LIVE {source.Name} · {rows.Count} candidates · {rows.FirstOrDefault()?.Title} · {rows.FirstOrDefault()?.Artist} · {rows.FirstOrDefault()?.DurationSeconds} s"));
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
