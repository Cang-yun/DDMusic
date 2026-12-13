using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static partial class CatalogueLyrics
{
    private static readonly HttpClient Client = SourceHttp.CreateClient();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int MaxLyricBytes = 256 * 1024;
    private static readonly IReadOnlyDictionary<string, string> MiguHeaders = new Dictionary<string, string>
    {
        ["Referer"] = "https://app.c.nf.migu.cn/",
        ["User-Agent"] = "Mozilla/5.0 (Linux; Android 10) AppleWebKit/537.36 Chrome/131.0.0.0 Mobile Safari/537.36"
    };
    private static readonly byte[] KugouKey =
        [0x40, 0x47, 0x61, 0x77, 0x5e, 0x32, 0x74, 0x47, 0x51, 0x36, 0x31, 0x2d, 0xce, 0xd2, 0x6e, 0x69];

    public static async Task<LyricText?> GetAsync(TrackItem track, CancellationToken ct)
    {
        var data = track.ProviderData.GetValueOrDefault();
        var info = data.Get("lxMusicInfo");
        string platform = data.Str("lxSource");
        string id = info.Str("songmid", track.ItemId);
        if (data.Str("lyric") is { Length: > 0 } provided && LrcParser.Parse(provided).Count > 0)
            return new(provided, data.Str("translation"));
        string lyricUrl = data.Str("lyricUrl", info.Str("lrcUrl"));
        if (SourceHttp.TryUri(lyricUrl, out var uri, allowHttp: true))
        {
            string direct = DecodeText(await DownloadAsync(new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri,
                ct, platform == "mg" ? MiguHeaders : null));
            if (LrcParser.Parse(direct).Count > 0) return new(direct);
        }
        return platform switch
        {
            "kw" when IsId(id) => await GetKuwoAsync(id, ct),
            "kg" when IsId(info.Str("hash")) => await GetKugouAsync(track, info.Str("hash"), ct),
            "wy" when IsId(id) => await GetNeteaseAsync(id, ct),
            "tx" when IsId(id) => await GetQqAsync(id, ct),
            "mg" when IsId(info.Str("contentId")) => await GetMiguAsync(info.Str("contentId"), lyricUrl, ct),
            _ => null
        };
    }

    private static bool IsId(string value) => value.Length is > 0 and <= 80 && value.All(char.IsAsciiLetterOrDigit);

    private static async Task<LyricText?> GetKuwoAsync(string id, CancellationToken ct)
    {
        // Kuwo's lyric response is zlib-wrapped and may carry the word-timed LRCX payload.
        var bytes = await DownloadAsync($"https://mlyric.kuwo.cn/mobi.s?f=web&type=lyric&lrcx=1&rid={id}&encode=utf8", ct);
        int body = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
        if (body >= 10)
        {
            string header = Encoding.ASCII.GetString(bytes, 0, body);
            if (header.StartsWith("tp=content", StringComparison.OrdinalIgnoreCase))
            {
                var plain = await InflateAsync(bytes, body + 4, ct);
                if (header.Contains("lrcx=1", StringComparison.OrdinalIgnoreCase))
                {
                    plain = DecodeBase64(DecodeText(plain));
                    ApplyKey(plain, 0, "yeelion"u8);
                }
                var parsed = SplitKuwoLines(DecodeText(plain));
                if (parsed.Lyric.Length > 0) return parsed;
            }
        }

        using var doc = await DownloadJsonAsync($"https://m.kuwo.cn/newh5/singles/songinfoandlrc?musicId={id}", ct);
        var lines = doc?.RootElement.Get("data").Get("lrclist").Rows() ?? [];
        var lrc = new StringBuilder();
        foreach (var line in lines)
        {
            var time = line.Get("time");
            double seconds = time.ValueKind == JsonValueKind.Number ? line.Number("time") :
                double.TryParse(line.Str("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTime) ? parsedTime : -1;
            if (seconds is >= 0 and <= 86400 && line.Str("lineLyric") is { Length: > 0 } text)
                lrc.AppendLine(TimeTag((long)Math.Round(seconds * 1000)) + text);
        }
        return lrc.Length > 0 ? new(lrc.ToString()) : null;
    }

    internal static LyricText SplitKuwoLines(string raw)
    {
        var lyrics = new StringBuilder();
        var translation = new StringBuilder();
        var firstLines = new Dictionary<string, string>();
        foreach (string line in raw.Split('\n'))
        {
            var match = LrcLine().Match(line.Trim());
            if (!match.Success) continue;
            string text = WordTimes().Replace(WebUtility.HtmlDecode(match.Groups[2].Value), "").Trim();
            if (text.Length == 0) continue;
            string tag = match.Groups[1].Value;
            if (firstLines.TryAdd(tag, text)) lyrics.AppendLine(tag + text);
            else if (firstLines[tag] != text) translation.AppendLine(tag + text);
        }
        return new(lyrics.ToString(), translation.Length > 0 ? translation.ToString() : null);
    }

    private static async Task<LyricText?> GetKugouAsync(TrackItem track, string hash, CancellationToken ct)
    {
        const string gateway = "https://lyrics.kugou.com/";
        var headers = new Dictionary<string, string> { ["User-Agent"] = "KuGou2012-9020-ExpandSearchManager" };
        using var search = await DownloadJsonAsync(gateway + "search?ver=1&man=yes&client=pc&lrctxt=1&hash=" + hash +
            "&timelength=" + track.DurationMs.ToString(CultureInfo.InvariantCulture) + "&keyword=" + Uri.EscapeDataString(track.Name), ct, headers);
        var candidate = search?.RootElement.Get("candidates").Rows().FirstOrDefault() ?? default;
        string id = candidate.Str("id", candidate.Int("id").ToString(CultureInfo.InvariantCulture));
        string key = candidate.Str("accesskey");
        if (!IsId(id) || id == "0" || key.Length is 0 or > 256) return null;
        string format = candidate.Int("krctype") == 1 && candidate.Int("contenttype") != 1 ? "krc" : "lrc";
        using var result = await DownloadJsonAsync(gateway + $"download?ver=1&client=pc&id={id}&fmt={format}&charset=utf8&accesskey=" +
            Uri.EscapeDataString(key), ct, headers);
        if (result?.RootElement.Get("content") is not { ValueKind: JsonValueKind.String } content) return null;
        var bytes = DecodeBase64(content.GetString() ?? "");
        if (!bytes.AsSpan().StartsWith("krc1"u8)) return new(DecodeText(bytes));
        ApplyKey(bytes, 4, KugouKey);
        string raw = DecodeText(await InflateAsync(bytes, 4, ct));
        var lrc = new StringBuilder();
        foreach (string line in raw.Split('\n'))
        {
            var match = KrcLine().Match(line.Trim());
            if (match.Success && long.TryParse(match.Groups[1].Value, out long ms))
                lrc.AppendLine(TimeTag(ms) + WordTimes().Replace(match.Groups[2].Value, ""));
        }
        return lrc.Length > 0 ? new(lrc.ToString()) : null;
    }

    private static async Task<LyricText?> GetNeteaseAsync(string id, CancellationToken ct)
    {
        using var doc = await DownloadJsonAsync($"https://music.163.com/api/song/lyric?id={id}&lv=-1&tv=-1", ct,
            new Dictionary<string, string> { ["Referer"] = "https://music.163.com/" });
        return doc == null ? null : new(doc.RootElement.Get("lrc").Str("lyric"), doc.RootElement.Get("tlyric").Str("lyric"));
    }

    private static async Task<LyricText?> GetQqAsync(string id, CancellationToken ct)
    {
        using var doc = await DownloadJsonAsync("https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?format=json&nobase64=0&songmid=" + id,
            ct, new Dictionary<string, string> { ["Referer"] = "https://y.qq.com/portal/player.html" });
        return doc == null ? null : new(
            WebUtility.HtmlDecode(DecodeText(DecodeBase64(doc.RootElement.Str("lyric")))),
            WebUtility.HtmlDecode(DecodeText(DecodeBase64(doc.RootElement.Str("trans")))));
    }

    // Migu omits duration from search rows. Look up only the shortlisted recording IDs
    // together, so the matcher can distinguish the studio, live and remastered versions.
    internal static async Task FillMiguDurationsAsync(IEnumerable<TrackItem> tracks, CancellationToken ct)
    {
        var pending = tracks.Where(track => track.DurationMs <= 0)
            .Select(track => (Track: track, Id: track.ProviderData.GetValueOrDefault().Get("lxMusicInfo").Str("contentId")))
            .Where(row => IsId(row.Id)).Take(6).ToList();
        if (pending.Count == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            string ids = Uri.EscapeDataString(string.Join('|', pending.Select(row => row.Id)));
            using var doc = await DownloadJsonAsync(
                $"https://c.musicapp.migu.cn/MIGUM2.0/v1.0/content/resourceinfo.do?resourceType=2&resourceId={ids}",
                deadline.Token, MiguHeaders);
            foreach (var resource in doc?.RootElement.Get("resource").Rows() ?? [])
            {
                if (!TimeSpan.TryParseExact(resource.Str("length"), @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var duration)) continue;
                foreach (var row in pending.Where(row => row.Id == resource.Str("contentId")))
                    row.Track.DurationMs = (long)duration.TotalMilliseconds;
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { /* Still allow manual preview. */ }
    }

    private static async Task<LyricText?> GetMiguAsync(string contentId, string previousUrl, CancellationToken ct)
    {
        using var doc = await DownloadJsonAsync(
            $"https://c.musicapp.migu.cn/MIGUM2.0/v1.0/content/resourceinfo.do?resourceType=2&resourceId={contentId}",
            ct, MiguHeaders);
        var resource = doc?.RootElement.Get("resource").Rows().FirstOrDefault() ?? default;
        string url = resource.Str("lrcUrl");
        if (url == previousUrl || !SourceHttp.TryUri(url, out var uri, allowHttp: true)) return null;
        string lrc = DecodeText(await DownloadAsync(new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri, ct, MiguHeaders));
        return lrc.Length > 0 ? new(lrc) : null;
    }

    private static string TimeTag(long ms) => FormattableString.Invariant($"[{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]");

    private static void ApplyKey(byte[] bytes, int start, ReadOnlySpan<byte> key)
    {
        for (int i = start; i < bytes.Length; i++) bytes[i] ^= key[(i - start) % key.Length];
    }

    private static async Task<byte[]> InflateAsync(byte[] bytes, int start, CancellationToken ct)
    {
        using var input = new MemoryStream(bytes, start, bytes.Length - start);
        await using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await zlib.ReadAsync(buffer, ct)) != 0)
        {
            if (result.Length + read > MaxLyricBytes) throw new InvalidDataException("歌词数据超出大小限制");
            result.Write(buffer, 0, read);
        }
        return result.ToArray();
    }

    private static byte[] DecodeBase64(string value)
    {
        try { return Convert.FromBase64String(value); } catch (FormatException) { return []; }
    }

    private static string DecodeText(byte[] bytes)
    {
        try { return StrictUtf8.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return CodePagesEncodingProvider.Instance.GetEncoding("GB18030")!.GetString(bytes); }
    }

    private static async Task<JsonDocument?> DownloadJsonAsync(string url, CancellationToken ct, IReadOnlyDictionary<string, string>? headers = null)
    {
        string text = DecodeText(await DownloadAsync(url, ct, headers)).Trim();
        return text.StartsWith('{') ? JsonDocument.Parse(text) : null;
    }

    private static async Task<byte[]> DownloadAsync(string url, CancellationToken ct, IReadOnlyDictionary<string, string>? headers = null)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var response = await SourceHttp.SendAsync(Client, url, deadline.Token, headers: headers);
                return response.IsSuccessStatusCode ? await SourceHttp.ReadBytesAsync(response.Content, MaxLyricBytes, deadline.Token) : [];
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or IOException or OperationCanceledException)
            {
                // A single retry handles transient CDN failures before the matcher tries another source.
            }
        }
        return [];
    }

    [GeneratedRegex(@"^(\[\d{1,2}:\d{2}(?:[.:]\d{1,3})?\])(.*)$")]
    private static partial Regex LrcLine();
    [GeneratedRegex(@"^\[(\d{1,8}),\d+\](.*)$")]
    private static partial Regex KrcLine();
    [GeneratedRegex(@"<-?\d+,-?\d+(?:,\d+)?>")]
    private static partial Regex WordTimes();
}
