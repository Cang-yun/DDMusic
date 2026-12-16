using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CloudLitePlayer.Services;

internal static partial class CatalogueLyrics
{
    // YRC marks each syllable before the text, QRC and MRC after it. Convert their
    // absolute times to the relative tags used by LX, deriving both tracks together.
    [GeneratedRegex(@"\((\d{1,9}),(\d{1,9})(?:,\d{1,9})?\)")]
    private static partial Regex AbsoluteTime();

    internal static LyricText? SplitAbsoluteLines(string raw, bool prefixTimes, string? translation = null)
    {
        var plain = new StringBuilder();
        var synced = new StringBuilder();
        const string attribute = "LyricContent=\"";
        int start = raw.IndexOf(attribute, StringComparison.Ordinal);
        if (start >= 0)
        {
            raw = raw[(start + attribute.Length)..];
            int end = raw.IndexOf("\"/>", StringComparison.Ordinal);
            if (end >= 0) raw = raw[..end];
        }
        foreach (string line in WebUtility.HtmlDecode(raw).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var row = KrcLine().Match(line);
            if (!row.Success)
            {
                if (LrcLine().IsMatch(line)) plain.AppendLine(line);
                continue;
            }
            int ms = int.Parse(row.Groups[1].ValueSpan);
            string tag = TimeTag(ms);
            string text = row.Groups[2].Value;
            string lyric = AbsoluteTime().Replace(text, "").Trim();
            if (lyric.Length == 0) continue;
            plain.AppendLine(tag + lyric);
            var terms = AbsoluteTime().Matches(text);
            if (terms.Count == 0) continue;
            synced.Append(tag);
            int cursor = 0;
            for (int i = 0; i < terms.Count; i++)
            {
                var term = terms[i];
                int offset = Math.Max(0, int.Parse(term.Groups[1].ValueSpan) - ms);
                int after = term.Index + term.Length;
                if (prefixTimes && i == 0) synced.Append(text.AsSpan(0, term.Index));
                synced.Append('<').Append(offset).Append(',').Append(term.Groups[2].ValueSpan).Append('>');
                if (prefixTimes)
                    synced.Append(text.AsSpan(after, (i + 1 < terms.Count ? terms[i + 1].Index : text.Length) - after));
                else
                    synced.Append(text.AsSpan(cursor, term.Index - cursor));
                cursor = after;
            }
            if (!prefixTimes) synced.Append(text.AsSpan(cursor));
            synced.AppendLine();
        }
        return plain.Length == 0 ? null : new(plain.ToString(), translation,
            WordLyric: synced.Length == 0 ? null : synced.ToString());
    }

    // Leave time for the original line-based endpoint if the richer format is unavailable.
    private static async Task<LyricText?> TryTimedAsync(Func<CancellationToken, Task<LyricText?>> fetch, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(1800));
        try
        {
            var result = await fetch(timeout.Token);
            return result != null && LyricsMatcher.IsUsable(result) ? result : null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is JsonException or FormatException or InvalidDataException or IOException or HttpRequestException or OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<LyricText?> GetNeteaseAsync(string id, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["Referer"] = "https://music.163.com/" };
        var lyric = await TryTimedAsync(async token =>
        {
            using var doc = await DownloadJsonAsync(
                $"https://music.163.com/api/song/lyric/v1?id={id}&cp=false&lv=-1&tv=-1&kv=-1&yv=-1&ytv=-1&yrv=-1&rv=-1",
                token, headers);
            if (doc == null) return null;
            var data = doc.RootElement;
            string translation = data.Get("tlyric").Str("lyric");
            var timed = SplitAbsoluteLines(data.Get("yrc").Str("lyric"), true, data.Get("ytlrc").Str("lyric", translation));
            var ordinary = new LyricText(data.Get("lrc").Str("lyric"), translation);
            return timed != null && (DesktopWordTiming.HasUsableWords(timed) || !LyricsMatcher.IsUsable(ordinary)) ? timed : ordinary;
        }, ct);
        if (lyric != null) return lyric;
        using var fallback = await DownloadJsonAsync($"https://music.163.com/api/song/lyric?id={id}&lv=-1&tv=-1", ct, headers);
        return fallback == null ? null : new(fallback.RootElement.Get("lrc").Str("lyric"), fallback.RootElement.Get("tlyric").Str("lyric"));
    }

    private static async Task<LyricText?> GetQqAsync(string id, JsonElement info, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = "https://y.qq.com/", ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36"
        };
        Task<JsonDocument?> Request(object req, CancellationToken token) =>
            DownloadJsonAsync("https://u.y.qq.com/cgi-bin/musicu.fcg", token, headers,
                JsonSerializer.Serialize(new { comm = new { ct = "19", cv = "1859", uin = "0" }, req }));

        var lyric = await TryTimedAsync(async token =>
        {
            if (!long.TryParse(info.Get("songId").ToString(), out long songId) || songId <= 0)
            {
                using var detail = await Request(new
                {
                    module = "music.pf_song_detail_svr", method = "get_song_detail_yqq",
                    param = new { song_type = 0, song_mid = id }
                }, token);
                songId = detail?.RootElement.Get("req").Get("data").Get("track_info").Int("id") ?? 0;
                if (songId <= 0) return null;
            }
            using var doc = await Request(new
            {
                module = "music.musichallSong.PlayLyricInfo", method = "GetPlayLyricInfo",
                param = new { songID = songId, format = "json", crypt = 1, ct = 19, cv = 1873, interval = 0,
                    lrc_t = 0, qrc = 1, qrc_t = 0, roma = 0, roma_t = 0, trans = 1, trans_t = 0, type = -1 }
            }, token);
            var data = doc?.RootElement.Get("req").Get("data") ?? default;
            var text = await ReadQrcAsync(data.Str("lyric"), token);
            if (text == null) return null;
            var translation = await ReadQrcAsync(data.Str("trans"), token);
            return text with { Translation = translation?.Lyric };
        }, ct);
        if (lyric != null) return lyric;
        using var fallback = await DownloadJsonAsync("https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?format=json&nobase64=0&songmid=" + id,
            ct, headers);
        return fallback == null ? null : new(
            WebUtility.HtmlDecode(DecodeText(DecodeBase64(fallback.RootElement.Str("lyric")))),
            WebUtility.HtmlDecode(DecodeText(DecodeBase64(fallback.RootElement.Str("trans")))));
    }

    private static async Task<LyricText?> ReadQrcAsync(string raw, CancellationToken ct)
    {
        if (raw.Length == 0) return null;
        try
        {
            if (raw[0] is not ('[' or '<'))
            {
                var compressed = LyricCodecs.Qrc.Decode(raw);
                raw = DecodeText(await InflateAsync(compressed, 0, ct));
            }
            return SplitAbsoluteLines(raw, false);
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or IOException) { return null; }
    }

    private static async Task<LyricText?> GetMiguAsync(JsonElement info, string lrcUrl, CancellationToken ct)
    {
        string mrcUrl = info.Str("mrcUrl", info.Str("mrcurl")), trcUrl = info.Str("trcUrl");
        string contentId = info.Str("contentId");
        async Task<string> ReadAsync(string url, CancellationToken token)
        {
            if (!SourceHttp.TryUri(url, out var uri, allowHttp: true)) return "";
            var https = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
            return DecodeText(await DownloadAsync(https.Uri.AbsoluteUri, token, MiguHeaders));
        }

        var lyric = await TryTimedAsync(async token =>
        {
            if (mrcUrl.Length == 0 && IsId(contentId))
            {
                using var doc = await DownloadJsonAsync(
                    $"https://c.musicapp.migu.cn/MIGUM2.0/v1.0/content/resourceinfo.do?resourceType=2&resourceId={contentId}",
                    token, MiguHeaders);
                var resource = doc?.RootElement.Get("resource").Rows().FirstOrDefault() ?? default;
                lrcUrl = resource.Str("lrcUrl", lrcUrl);
                mrcUrl = resource.Str("mrcUrl");
                trcUrl = resource.Str("trcUrl", trcUrl);
            }
            if (mrcUrl.Length == 0) return null;
            string raw = LyricCodecs.DecodeMrc(await ReadAsync(mrcUrl, token));
            return SplitAbsoluteLines(raw, false);
        }, ct);
        if (lyric == null)
        {
            string plain = await ReadAsync(lrcUrl, ct);
            if (LrcParser.Parse(plain).Count == 0) return null;
            lyric = new(plain);
        }
        if (trcUrl.Length == 0) return lyric;
        var translation = await TryTimedAsync(async token => new LyricText(await ReadAsync(trcUrl, token)), ct);
        return lyric with { Translation = translation?.Lyric };
    }
}
