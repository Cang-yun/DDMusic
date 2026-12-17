using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;

if (args.Contains("--installed-paths", StringComparer.Ordinal))
{
    string root = Path.Combine(AppContext.BaseDirectory, "Data");
    Check(MediaIdentity.IsInstalled && MediaIdentity.DataDirectory == root &&
          MediaIdentity.AudioCacheDirectory == Path.Combine(root, "audio-cache"), "installed data and audio buffer paths stay beside the executable");
    using var libraryCheck = new LocalLibrary();
    using var coverCheck = new ImageCacheService();
    libraryCheck.Playlists();
    AppSettingsService.Save(new AppSettings { CoverCacheLimitMB = 325 });
    Check(AppSettingsService.Load().CoverCacheLimitMB == 325, "custom cover cap persists in app-local settings");
    Check(File.Exists(Path.Combine(root, "library.db")) && File.Exists(Path.Combine(root, "settings.json")) &&
          Directory.Exists(Path.Combine(root, "covers")), "installed library, settings, and cover cache initialize under Data");
    return;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var ct = timeout.Token;
if (args is ["--update-stage", var package])
{
    await UpdateChecks.StageAsync(package, ct);
    return;
}
if (args is ["--update-live"])
{
    var release = await UpdateService.Shared.CheckAsync(ct);
    Console.WriteLine($"Installed v{AppSettings.CurrentAppVersion}, newer stable version: {release?.Version.ToString() ?? "none"}");
    return;
}
await UpdateChecks.RunAsync(Check, ct);
if (args.Contains("--collection-live"))
{
    using var collectionClient = new BilibiliApiClient();
    var collection = await collectionClient.GetCollectionAsync("BV16VUTz4E5g", false, ct);
    Check(collection.Key == "season_1938619" && collection.Tracks.Count >= 2 &&
        collection.Tracks.Any(t => t.ExternalId == "BV16VUTz4E5g") &&
        collection.Tracks.All(t => t.Source == MusicSource.Bilibili && t.Name.Length > 0 && t.BilibiliCid > 0) &&
        collection.Tracks.Select(t => t.ItemId).Distinct().Count() == collection.Tracks.Count,
        $"live Bilibili collection preserves video identities and CIDs ({collection.Tracks.Count} tracks)");
    return;
}
BilibiliCollectionChecks.Run(Check);
await AlbumChecks.RunAsync(args.Contains("--album-live"), Check, ct);
if (args.Contains("--album-live")) return;
await PlaylistExchangeChecks.Run(Check);
await PlatformSelectionChecks.RunAsync(Check, ct);
await ScriptQualityChecks.RunAsync(Check, ct);
await LyricChecks.RunAsync(args, Check, ct);
await ChartChecks.RunAsync(args.Contains("--charts-live", StringComparer.Ordinal), Check, ct);
var storedTrack = new SavedTrackSnapshot
{
    Source = MusicSource.Script, Artists = @"鸣潮先约电台\\u0026jixwang\\u0026云之泣",
    ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "kw" })
}.ToTrackItem();
Check(storedTrack.ArtistList.Select(artist => artist.Name).SequenceEqual(new[] { "鸣潮先约电台", "jixwang", "云之泣" }),
    "legacy escaped collaborations render as separate artists");
var normalizedLyric = CatalogueLyrics.SplitKuwoLines("[00:01.00]<0,300>first<300,200> line\n[00:01.00]translation");
Check(LrcParser.Parse(normalizedLyric.Lyric, normalizedLyric.Translation).Single() is { Text: "first line", Translation: "translation" },
    "word-timed Kuwo payload becomes synced lines with a separate translation");
byte[] CoverBytes(int width, int height)
{
    int stride = width * 4;
    var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[stride * height], stride);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var output = new MemoryStream();
    encoder.Save(output);
    return output.ToArray();
}

await CoverCacheChecks.RunAsync(CoverBytes, Check, ct);
var smallCover = ImageCacheService.DecodeBitmap(CoverBytes(320, 180), ImageCacheService.PlaybackArtworkSize);
Check(smallCover.PixelWidth == 320 && smallCover.PixelHeight == 180, "playback preserves a small source without upscaling");
var portraitCover = ImageCacheService.DecodeBitmap(CoverBytes(800, 1600), ImageCacheService.PlaybackArtworkSize);
Check(portraitCover.PixelWidth == 600 && portraitCover.PixelHeight == 1200, "playback bounds the longer edge while preserving portrait proportions");
var coverTrack = new TrackItem { Source = MusicSource.Bilibili, CoverUrl = "https://i0.hdslb.com/bfs/archive/cover.jpg@320w.webp" };
Check(ImageCacheService.PlaybackArtworkUrls(coverTrack).First() == "https://i0.hdslb.com/bfs/archive/cover.jpg",
    "playback strips Bilibili thumbnail transforms and tries the original first");
Check(coverTrack.ThumbCoverUrl == "https://i0.hdslb.com/bfs/archive/cover.jpg@96w.jpg",
    "Bilibili list artwork requests a small thumbnail from the CDN");
coverTrack.CoverUrl = "https://other.example.org/cover.jpg@320w.webp";
coverTrack.ProviderData = JsonSerializer.SerializeToElement(new { artworkHd = "https://other.example.org/original.jpg" });
Check(ImageCacheService.PlaybackArtworkUrls(coverTrack).SequenceEqual(new[] { "https://other.example.org/original.jpg", coverTrack.CoverUrl }),
    "plugin high-resolution artwork takes precedence and unknown cover URLs retain their transformations");

if (args.Contains("--artwork-live", StringComparer.Ordinal))
{
    using var biliClient = new BilibiliApiClient();
    var biliCoverTrack = (await biliClient.GetPartsAsync("BV1GJ411x7h7", ct))[0];
    biliCoverTrack.CoverUrl += "@320w.jpg";
    var kugou = new TrackItem { CoverUrl = "https://imge.kugou.com/stdmusic/400/20241204/20241204170044455535.jpg" };
    var qq = new TrackItem { CoverUrl = "https://y.gtimg.cn/music/photo_new/T002R500x500M000000MkMni19ClKG.jpg" };
    var cache = Directory.CreateTempSubdirectory("DDMusic-live-artwork-");
    using var covers = new ImageCacheService(cache.FullName);
    var thumb = await covers.GetImageAsync(biliCoverTrack.ThumbCoverUrl, ImageCacheService.PlaybackArtworkSize, ct);
    Check(thumb?.PixelWidth == 96 && thumb.PixelHeight == 54,
        $"Bilibili serves a {thumb?.PixelWidth}x{thumb?.PixelHeight} search thumbnail");
    foreach (var (name, item, minimum) in new[] { ("Bilibili", biliCoverTrack, 1000), ("Kugou", kugou, 1000), ("QQ", qq, 800) })
    {
        var upgraded = await covers.GetPlaybackArtworkAsync(item, ct);
        Check(upgraded != null && Math.Max(upgraded.PixelWidth, upgraded.PixelHeight) >= minimum,
            $"{name} high-resolution playback cover decodes at {upgraded?.PixelWidth}x{upgraded?.PixelHeight}");
    }
}

var script = """
    module.exports = {
      id: 'fixture', name: 'Fixture', apiVersion: 1, qualities: ['aac'],
      async search(q, page) {
        await Promise.resolve();
        return { tracks: [{ id: q, title: q, duration: 8 }], hasMore: page === 1 };
      },
      async getMediaSource(track, quality) {
        return { url: 'https://example.org/audio.m4a', quality, headers: { Referer: 'https://example.org/' } };
      },
      async getPlaylist(id) { return [{ id, title: 'First entry' }]; }
    };
    """;
var inspected = await ScriptHost.ExecuteAsync(new(script, "inspect", null), ct);
Check(inspected.Str("id") == "fixture" && inspected.Get("methods").Rows().Count() == 3, "plugin capability discovery");
var search = await ScriptHost.ExecuteAsync(new(script, "search", new object[] { "曲目", 1 }), ct);
Check(search.Bool("hasMore") && search.Get("tracks").Rows().Single().Str("title") == "曲目", "asynchronous script search");
var stream = await ScriptHost.ExecuteAsync(new(script, "getMediaSource", new object[] { new { id = "song" }, "aac" }), ct);
Check(stream.Str("quality") == "aac" && stream.Get("headers").Str("Referer") == "https://example.org/", "requested quality and stream metadata");

using (var redirect = new HttpClient(new ImportResponseHandler(request => request.RequestUri!.AbsolutePath == "/latest"
    ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("/source.js", UriKind.Relative) } }
    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("\uFEFF" + script, Encoding.UTF8, "application/javascript") })))
{
    var fromWeb = await ScriptRegistry.DownloadScriptAsync(redirect, new Uri("https://example.org/latest"), ct);
    Check(fromWeb == script, "online source follows HTTPS redirect and strips UTF-8 BOM");
}
using (var html = new HttpClient(new ImportResponseHandler(_ => new(HttpStatusCode.OK)
{
    Content = new StringContent("<html>Sign in</html>", Encoding.UTF8, "text/html")
})))
{
    await RejectInvalidDownloadAsync(html, "HTML returned by a script URL is rejected");
}
using (var oversized = new HttpClient(new ImportResponseHandler(_ => new(HttpStatusCode.OK)
{
    Content = new StringContent(new string('x', ScriptHost.MaxSourceBytes + 1), Encoding.UTF8, "application/javascript")
})))
{
    await RejectInvalidDownloadAsync(oversized, "script response larger than the import limit is rejected");
}

var lx = """
    const { EVENT_NAMES, on, send, request } = window.lx;
    on(EVENT_NAMES.request, async ({info}) => 'https://example.org/' + info.type);
    send(EVENT_NAMES.inited, { sources: { local: { actions: ['musicUrl'] } } });
    """;
var legacy = await ScriptHost.ExecuteAsync(new(lx, "inspect", null), ct);
Check(legacy.Bool("lx"), "LX compatibility discovery");
var legacyStream = await ScriptHost.ExecuteAsync(new(lx, "musicUrl", new[] { new { info = new { type = "320k" } } }, true), ct);
Check(legacyStream.GetString() == "https://example.org/320k", "LX quality request");
Check(!SourceHttp.TryUri("file:///C:/example", out _) && !SourceHttp.TryUri("https://127.0.0.1/", out _) &&
    !SourceHttp.IsMediaHeader("Referer", "https://example.org/\r\nCookie: value"), "provider input validation");

string db = Path.Combine(Path.GetTempPath(), $"ddmusic-protocol-check-{Guid.NewGuid():N}.db");
TrackItem bili = Track("bilibili", "BV-test:1", MusicSource.Bilibili);
TrackItem other = Track("sample", "BV-test:1", MusicSource.Script);
bili.CoverUrl = "https://example.org/landscape.jpg";
long playlist;
try
{
    using (var library = new LocalLibrary(db))
    {
        playlist = library.Create("练习歌单");
        Check(library.Add(playlist, bili) && library.Add(playlist, other) && !library.Add(playlist, other),
            "mixed source playlist de-duplicates within a provider");
        library.SaveLyric(bili, new("[00:01.000]第一句"), 450, true);
        library.SaveLyric(bili, new("[00:01.000]Another"), 0, false);
    }
    using (var restored = new LocalLibrary(db))
    {
        Check(restored.Playlists().Single(row => row.Id == playlist).TrackCount == 2, "playlist survives reopen");
        Check(restored.Playlists().Single(row => row.Id == playlist) is { CoverSource: MusicSource.Bilibili } entry &&
              entry.CoverUrl == bili.CoverUrl, "existing playlist derives its cover and aspect policy from the first song with art");
        Check(restored.Tracks(playlist).Select(row => row.ProviderId).SequenceEqual(new[] { "bilibili", "sample" }),
            "mixed source order survives reopen");
        Check(restored.Move(playlist, other, -1) && restored.Tracks(playlist)[0].ProviderId == "sample",
            "playlist reordering persists");
        Check(restored.Playlists().Single(row => row.Id == playlist).CoverUrl == bili.CoverUrl,
            "tracks without artwork are skipped when picking a playlist cover");
        Check(restored.GetLyric(bili) is { OffsetMs: 450, Value.Lyric: "[00:01.000]第一句" },
            "automatic lyrics cannot overwrite a manual binding");
        restored.Remove(playlist, other);
        Check(restored.Tracks(playlist).Single().ProviderId == "bilibili", "remove is scoped to one track");
        other.CoverUrl = "https://example.org/album.jpg";
        restored.Add(playlist, other);
        restored.SetPlaylistCover(playlist, other);
        using (var reopened = new LocalLibrary(db))
        {
            var chosen = reopened.Playlists().Single(p => p.Id == playlist);
            Check(chosen.CoverSource == MusicSource.Script && chosen.CoverUrl == other.CoverUrl && chosen.TrackCount == 2,
                "custom cover survives reopen and distinguishes the same item ID on different sources");
        }
        restored.Move(playlist, other, -1);
        restored.Move(playlist, other, 1);
        Check(restored.Playlists().Single(p => p.Id == playlist).CoverUrl == other.CoverUrl,
            "custom cover survives reordering");
        restored.SetPlaylistCover(playlist, null);
        Check(restored.Playlists().Single(p => p.Id == playlist).CoverUrl == bili.CoverUrl,
            "automatic cover restores original order");
        restored.SetPlaylistCover(playlist, other);
        restored.Remove(playlist, other);
        restored.Add(playlist, other);
        Check(restored.Playlists().Single(p => p.Id == playlist).CoverUrl == bili.CoverUrl,
            "removing the chosen track clears the cover selection permanently");
        restored.Remove(playlist, other);
        restored.Remove(playlist, bili);
        Check(restored.Playlists().Single(row => row.Id == playlist).CoverUrl.Length == 0,
            "empty playlists fall back to the placeholder");
    }
}
finally { File.Delete(db); }

int bundleIndex = Array.IndexOf(args, "--bundle");
if (bundleIndex >= 0)
{
    string executable = Path.GetFullPath(args[bundleIndex + 1]);
    var discovered = await ScriptHost.CallAsync(new(script, "inspect", null), ct, executable);
    Check(discovered.Str("id") == "fixture", "published worker handles script inspection end to end");
    var invoked = await ScriptHost.CallAsync(new(script, "search", new object[] { "曲目", 1 }), ct, executable);
    Check(invoked.Get("tracks").Rows().Single().Str("title") == "曲目", "published worker preserves UTF-8 and asynchronous operations");

    int urlIndex = Array.IndexOf(args, "--import-url");
    var folder = Directory.CreateTempSubdirectory("ddmusic-online-check-");
    try
    {
        var registry = new ScriptRegistry(folder.FullName, (request, token) => ScriptHost.CallAsync(request, token, executable));
        if (urlIndex >= 0)
        {
            var plugin = await registry.ImportFromUrlAsync(args[urlIndex + 1], ct);
            Check(plugin.ImportUrl != null && new ScriptRegistry(folder.FullName).Plugins.Single().Id == plugin.Id,
                $"online import persists {plugin.Name} {plugin.Version} in an isolated registry");
            if (args.Contains("--catalogue-lyrics", StringComparer.Ordinal))
            {
                var kuwo = registry.FindCatalogue("kw")!;
                var page = await kuwo.SearchAsync("且听风吟", 1, ct);
                var song = page.Tracks.Single(track => track.ItemId == "621735399");
                Check(song.Name == "且听风吟" && song.Artists == "鸣潮先约电台、jixwang、云之泣" && song.Album == "万声弥新",
                    "live Kuwo metadata matches the reported recording and all three artists");
                var lyrics = await kuwo.GetLyricsAsync(song, ct);
                var lines = LrcParser.Parse(lyrics?.Lyric, lyrics?.Translation);
                Check(lines.Count >= 50 && lines.Any(line => line.Text.Contains("jixwang", StringComparison.Ordinal)) &&
                      lines[^1].Time > TimeSpan.FromMinutes(3),
                    $"the original Kuwo recording provides {lines.Count} timed lyric lines");
                var artCache = Directory.CreateTempSubdirectory("DDMusic-kw-covers-");
                using var art = new ImageCacheService(artCache.FullName);
                var cover = await art.GetPlaybackArtworkAsync(song, ct);
                Check(cover is { PixelWidth: 1000, PixelHeight: 1000 },
                    "the same recording loads the 1000x1000 album cover on the normal playback path");

                await Task.WhenAll(new[] { "kg", "tx", "wy", "mg" }.Select(async platform =>
                {
                    var provider = registry.FindCatalogue(platform)!;
                    var result = await provider.SearchAsync("陀飞轮", 1, ct);
                    var hit = result.Tracks.First(track => track.Name == "陀飞轮" &&
                        track.Artists.Contains("陈奕迅", StringComparison.Ordinal));
                    var own = await provider.GetLyricsAsync(hit, ct);
                    var timed = LrcParser.Parse(own?.Lyric);
                    Check(timed.Count > 20 && timed[^1].Time > TimeSpan.FromMinutes(1),
                        $"{platform} returned {timed.Count} native timed lyric lines");
                    var artwork = await art.GetPlaybackArtworkAsync(hit, ct);
                    Check(artwork != null && Math.Max(artwork.PixelWidth, artwork.PixelHeight) >= 800 &&
                          (platform != "wy" || artwork.PixelWidth == artwork.PixelHeight),
                        $"{platform} loads playback artwork at {artwork?.PixelWidth}x{artwork?.PixelHeight}");
                }));
                var qishui = registry.FindCatalogue("qs")!;
                var linked = (await qishui.SearchAsync("https://music.douyin.com/qishui/share/track?track_id=7588191739191625745", 1, ct)).Tracks.Single();
                var qishuiArtwork = await art.GetPlaybackArtworkAsync(linked, ct);
                Check(qishuiArtwork is { PixelWidth: >= 900, PixelHeight: >= 900 },
                    $"Qishui reconstructs the album image URL and loads {qishuiArtwork?.PixelWidth}x{qishuiArtwork?.PixelHeight} artwork");
            }
            if (args.Contains("--lx-live", StringComparer.Ordinal))
            {
                string[] platforms = ["wy", "tx", "kg", "kw", "mg", "qs"];
                Check(registry.EnabledLxPlatforms().ToHashSet().SetEquals(platforms), "the supplied LX script declares all six expected platforms");
                await Task.WhenAll(platforms.Select(async platform =>
                {
                    var source = registry.FindCatalogue(platform);
                    Check(source?.CanSearch == true && source.Name == ScriptRegistry.PlatformName(platform),
                        $"LX catalogue for {platform} uses the standalone label {source?.Name}");
                    string query = platform == "qs" ? "https://music.douyin.com/qishui/share/track?track_id=7588191739191625745" : "轨迹";
                    var page = await source!.SearchAsync(query, 1, ct);
                    Check(page.Tracks.Count > 0 && page.Tracks.All(track => track.ProviderData!.Value.Str("lxSource") == platform),
                        $"live catalogue returned matching metadata for {platform}");
                }));
                var kuwo = registry.FindCatalogue("kw");
                var first = await kuwo!.SearchAsync("周杰伦 轨迹", 1, ct);
                var second = await kuwo.SearchAsync("周杰伦 轨迹", 2, ct);
                var hit = first.Tracks.First(t => t.Name.Contains("轨迹", StringComparison.Ordinal) && t.Artists.Contains("周杰伦", StringComparison.Ordinal));
                Check(hit.ProviderId == kuwo.Id && hit.ProviderData!.Value.Str("lxSource") == "kw" &&
                      hit.ProviderData.Value.Get("lxMusicInfo").Str("songmid") == hit.ItemId && hit.CoverUrl.StartsWith("https://"),
                    "live Kuwo catalogue returns the requested song, artwork, and compatible LX metadata");
                Check(first.HasMore && second.Tracks.Count > 0 && !first.Tracks.Select(t => t.ItemId).SequenceEqual(second.Tracks.Select(t => t.ItemId)),
                    "live Kuwo catalogue paginates through the published executable");
                var live = first.Tracks.Single(track => track.ItemId == "324949");
                await CheckFullLxRecording(kuwo, live, 380, ct);
                var kugou = registry.FindCatalogue("kg")!;
                var eason = (await kugou.SearchAsync("陀飞轮", 1, ct)).Tracks.First(track =>
                    track.Name == "陀飞轮" && track.Artists.Contains("陈奕迅", StringComparison.Ordinal) &&
                    track.Album.Contains("Time Flies", StringComparison.Ordinal));
                registry.Plugins[0] = plugin with { LxQualities = null };
                var easonQualities = await kugou.GetTrackQualitiesAsync(eason, ct) ?? [];
                Check(easonQualities.Any(option => option.Id == "128k") && easonQualities.Any(option => option.Id == "320k"),
                    $"the Kugou catalogue exposes recording qualities after restoring the legacy script declaration ({string.Join(", ", easonQualities.Select(option => option.Name))})");
                await CheckFullLxRecording(kugou, eason, 265, ct);
                await CheckLxQualityMetadataAsync(kugou, eason, ct);
                registry.SetEnabled(plugin, false);
                Check(!registry.EnabledLxPlatforms().Any() && registry.FindCatalogue("kw") == null,
                    "disabling the last compatible resolver hides its catalogues");
            }
        }

        string catalogueFile = Path.Combine(folder.FullName, "catalogue-test.js");
        string resolverFile = Path.Combine(folder.FullName, "resolver-test.js");
        await File.WriteAllTextAsync(catalogueFile, """
            module.exports = { id:'catalogue-test', name:'Catalogue', apiVersion:1,
              async search(q) { return { tracks:[{ id:'test', title:q,
                data:{ lxSource:'catalogue_fixture', lxMusicInfo:{ songmid:'test' } } }] }; }
            };
            """, ct);
        await File.WriteAllTextAsync(resolverFile, lx.Replace("local:", "catalogue_fixture:", StringComparison.Ordinal)
            .Replace("https://example.org/", "http://example.org/", StringComparison.Ordinal), ct);
        var catalogue = await registry.ImportAsync(catalogueFile, ct);
        var resolver = await registry.ImportAsync(resolverFile, ct);
        registry.SetEnabled(catalogue, true);
        var provider = registry.Find(catalogue.Id)!;
        var result = (await provider.SearchAsync("配套曲库", 1, ct)).Tracks.Single();
        var resolved = await provider.ResolveAsync(result, "320k", ct);
        Check(provider.CanSearch && registry.EnabledLx == null && result.Name == "配套曲库" && resolved.Url == null,
            "a standalone catalogue cannot invoke a disabled LX script");
        registry.SetEnabled(resolver, true);
        Check(registry.Find(catalogue.Id) == null && registry.EnabledSource?.Id == resolver.Id &&
              (await registry.LxPlayback.ResolveAsync(result, "320k", ct)).Url == "http://example.org/320k",
            "the enabled LX script handles its own platform metadata");
        try { await provider.SearchAsync("已停用", 1, ct); throw new Exception("stale source executed"); }
        catch (InvalidOperationException) { Check(true, "a stale search reference cannot invoke a disabled JS source"); }
    }
    finally
    {
        foreach (var file in folder.EnumerateFiles()) file.Delete();
        folder.Delete();
    }
}

static async Task CheckFullLxRecording(IMusicProvider provider, TrackItem track, double minimumDuration, CancellationToken ct)
{
    var media = await provider.ResolveAsync(track, MediaIdentity.DefaultQuality, ct);
    Check(media.Url != null, $"{provider.Name} returned an HTTP(S) audio URL for {track.Name}: {media.Error}");
    Console.WriteLine($"Resolved protocol {new Uri(media.Url!).Scheme}, LX platform {media.LxPlatform}");
    using var transport = new AudioTransport();
    string? audio = null;
    int flac = 0;
    try
    {
        Check(Bass.Init(0), "headless BASS initialized for the test recording");
        var loadFlac = typeof(BassGaplessEngine).GetMethod("LoadFlacPlugin",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        flac = (int)loadFlac.Invoke(null, [])!;
        Check(flac != 0, "packaged FLAC decoder loads");
        if (media.LxPlatform == "kg")
        {
            var firstAudio = Stopwatch.StartNew();
            int stream = await Task.Run(() => transport.OpenStreamingDecoder(media, ct), ct);
            Check(stream != 0, "Kugou opens a managed decoder without a local file");
            try
            {
                var pcm = new float[4096];
                int bytes = 0;
                while (firstAudio.Elapsed < TimeSpan.FromSeconds(5) && bytes <= 0)
                {
                    bytes = Bass.ChannelGetData(stream, pcm, pcm.Length * sizeof(float));
                    if (bytes <= 0) await Task.Delay(25, ct);
                }
                Check(bytes > 0, $"Kugou decodes audio straight from HTTP after {firstAudio.ElapsedMilliseconds} ms");
            }
            finally { Bass.StreamFree(stream); }
        }
        var download = Stopwatch.StartNew();
        audio = await transport.BufferAsync(media, ct);
        Check(audio != null, $"{provider.Name} buffered the recording {track.Name} in {download.ElapsedMilliseconds} ms");
        int handle = Bass.CreateStream(audio!, 0, 0, BassFlags.Decode | BassFlags.Prescan);
        double seconds = handle == 0 ? 0 : Bass.ChannelBytes2Seconds(handle, Bass.ChannelGetLength(handle));
        Check(seconds > minimumDuration, $"BASS decodes the full {track.Name} recording ({seconds:F1} s)");
        Bass.StreamFree(handle);
    }
    finally
    {
        if (flac != 0) Bass.PluginFree(flac);
        Bass.Free();
        if (audio != null) File.Delete(audio);
    }
}

static async Task CheckLxQualityMetadataAsync(IMusicProvider provider, TrackItem track, CancellationToken ct)
{
    using var transport = new AudioTransport();
    Check(Bass.Init(0), "headless decoder initializes to inspect actual LX playback quality");
    try
    {
        foreach (string requested in new[] { "128k", "320k" })
        {
            var media = await provider.ResolveAsync(track, requested, ct);
            Check(media.Url != null && media.ActualQuality == null, $"LX {requested} responds with a URL without quality metadata");
            var timer = Stopwatch.StartNew();
            int channel = await Task.Run(() => transport.OpenSeekableDecoder(media, ct), ct);
            Check(channel != 0, $"LX {requested} opens a seekable decoder in {timer.ElapsedMilliseconds} ms");
            try
            {
                var pcm = new float[4096];
                Check(Bass.ChannelSetPosition(channel, Bass.ChannelSeconds2Bytes(channel, 120)) &&
                      Bass.ChannelGetData(channel, pcm, pcm.Length * sizeof(float)) > 0,
                    $"LX {requested} decodes at the two-minute playback position");
                Check(Bass.ChannelGetInfo(channel, out var info) &&
                      Bass.ChannelGetAttribute(channel, ChannelAttribute.Bitrate, out float rate) && rate > 0,
                    $"LX {requested} exposes decoder metadata without plugin quality confirmation");
                var bitrate = Bass.ChannelGetAttribute(channel, ChannelAttribute.Bitrate);
                Check(info.ChannelType == ChannelType.MP3 && Math.Round(bitrate) == (requested == "128k" ? 128 : 320),
                    $"Actual LX {requested} is {info.ChannelType}, {bitrate:F0} kbps, {info.Frequency} Hz");
            }
            finally { Bass.StreamFree(channel); }
        }
    }
    finally { Bass.Free(); }
}

if (args.Contains("--live", StringComparer.Ordinal))
{
    using var client = new BilibiliApiClient();
    var qr = await client.CreateQrAsync(ct);
    Check(qr.Key.Length > 0, "Bilibili live QR creation");
    var track = (await client.GetPartsAsync("BV1xx411c7mD", ct))[0];
    Check(track.BilibiliCid > 0, "Bilibili live video and part");
    var lowQuality = await client.ResolveAsync(track, "30216", ct);
    Check(lowQuality.Url != null && lowQuality.ActualQuality != null, "Bilibili live low quality resolution");
    var media = await client.ResolveAsync(track, "30232", ct);
    Check(media.Url != null && media.ActualQuality != null, "Bilibili live medium quality resolution");
    Check(Bass.Init(0, 48000), "BASS headless decoder initializes");
    string? tempAudio = null;
    try
    {
        var url = AudioTransport.FormatNativeUrl(media);
        int handle = await Task.Run(() => Bass.CreateStream(url, 0, BassFlags.Decode | BassFlags.Float, null, IntPtr.Zero), ct);
        if (handle == 0)
        {
            Console.WriteLine($"BASS URL open result: {Bass.LastError}");
            using var buffer = new AudioTransport();
            tempAudio = await buffer.BufferAsync(media, ct);
            Check(tempAudio != null, "Bilibili download fallback");
            handle = Bass.CreateStream(tempAudio!, 0, 0, BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
            Check(handle != 0, $"BASS decodes downloaded audio ({Bass.LastError})");
        }
        else
        {
            Check(Bass.ChannelGetLength(handle) > 0, "BASS opens the live Bilibili network audio stream");
        }
        if (handle != 0)
        {
            long position = Bass.ChannelSeconds2Bytes(handle, 1.0);
            Check(Bass.ChannelSetPosition(handle, position), "BASS seeks in the resolved media");
            Bass.StreamFree(handle);
        }
    }
    finally
    {
        Bass.Free();
        if (tempAudio != null) File.Delete(tempAudio);
    }
    var results = await client.SearchAsync("music", 1, ct);
    Check(results.Tracks.Count > 0, "Bilibili live keyword search");
}

if (args.Contains("--bili-quality", StringComparer.Ordinal))
{
    using var client = new BilibiliApiClient();
    using var transport = new AudioTransport();
    var track = (await client.GetPartsAsync("BV1GJ411x7h7", ct))[0];
    var available = await client.GetTrackQualitiesAsync(track, ct) ?? [];
    string[] requested = ["30216", "30232", "30280"];
    Check(available.Select(option => option.Id).ToHashSet().SetEquals(requested),
        $"Bilibili lists tracks returned for the current video ({string.Join(", ", available.Select(option => option.Name))})");
    Check(Bass.Init(0), "BASS headless decoder initializes for Bilibili quality checks");
    var sizes = new List<long>();
    try
    {
        foreach (var quality in requested)
        {
            var media = await client.ResolveAsync(track, quality, ct);
            Check(media.ActualQuality == quality && media.Url != null, $"Bilibili returns requested quality {quality}");
            var opening = Stopwatch.StartNew();
            int downloaded = 0;
            int ranged = await Task.Run(() => transport.OpenSeekableDecoder(media, ct,
                bytes => Interlocked.Add(ref downloaded, bytes)), ct);
            Check(ranged != 0, $"Bilibili {quality} opens a seekable range decoder in {opening.ElapsedMilliseconds} ms");
            int bytesToStart;
            int bytesToSeek;
            try
            {
                var pcm = new float[4096];
                Check(Bass.ChannelGetData(ranged, pcm, pcm.Length * sizeof(float)) > 0, "Ranged decoder reads first audio");
                bytesToStart = Volatile.Read(ref downloaded);
                var seeking = Stopwatch.StartNew();
                Check(Bass.ChannelSetPosition(ranged, Bass.ChannelSeconds2Bytes(ranged, 120)), "Ranged decoder seeks to two minutes");
                Check(Bass.ChannelGetData(ranged, pcm, pcm.Length * sizeof(float)) > 0,
                    $"Ranged decoder reads audio at two minutes in {seeking.ElapsedMilliseconds} ms");
                bytesToSeek = Volatile.Read(ref downloaded);
            }
            finally { Bass.StreamFree(ranged); }
            if (quality == "30232")
            {
                int native = await Task.Run(() => Bass.CreateStream(AudioTransport.FormatNativeUrl(media), 0,
                    BassFlags.Decode | BassFlags.Float, null, IntPtr.Zero), ct);
                Console.WriteLine(native == 0 ? $"Bilibili direct opening result: {Bass.LastError}" : "Bilibili direct opening accepted");
                if (native != 0) Bass.StreamFree(native);
            }
            string? file = await transport.BufferAsync(media, ct);
            Check(file != null, $"Bilibili quality {quality} buffers and can be opened locally");
            try
            {
                sizes.Add(new FileInfo(file!).Length);
                Check(bytesToStart < sizes[^1] && bytesToSeek < sizes[^1],
                    $"Bilibili downloads {bytesToStart} bytes before first PCM and {bytesToSeek} bytes through seek, of {sizes[^1]} total");
                int handle = Bass.CreateStream(file!, 0, 0, BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
                Check(handle != 0 && Bass.ChannelGetLength(handle) > 0, $"Bilibili quality {quality} decodes, {sizes[^1]} bytes");
                Bass.StreamFree(handle);
            }
            finally { File.Delete(file!); }
        }
        Check(sizes.Distinct().Count() == 3, "all three requested Bilibili qualities delivered different audio representations");
    }
    finally { Bass.Free(); }
}

static TrackItem Track(string provider, string item, MusicSource source) => new()
{
    Id = MediaIdentity.ToQueueId(provider, item), ProviderId = provider, ItemId = item,
    Name = "Example", Source = source, BilibiliCid = source == MusicSource.Bilibili ? 5 : 0
};

static void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine($"PASS {description}");
}

async Task RejectInvalidDownloadAsync(HttpClient client, string description)
{
    try { await ScriptRegistry.DownloadScriptAsync(client, new Uri("https://example.org/source.js"), ct); }
    catch (InvalidDataException) { Check(true, description); return; }
    Check(false, description);
}

sealed class ImportResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(respond(request));
}
