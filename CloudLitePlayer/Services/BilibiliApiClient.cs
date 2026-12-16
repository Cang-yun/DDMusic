using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed record BilibiliCollection(string Key, string Title, string Uploader, string CoverUrl, List<TrackItem> Tracks);

internal sealed partial class BilibiliApiClient : IMusicProvider, IDisposable
{
    private const string Website = "https://www.bilibili.com/";
    private const string Passport = "https://passport.bilibili.com/x/passport-login/web/qrcode/";
    private const string Gateway = "https://api.bilibili.com";
    private static readonly string SessionFile = Path.Combine(MediaIdentity.DataDirectory, "bilibili.session");
    private readonly HttpClient _client = SourceHttp.CreateClient();
    private readonly HttpClient _apiClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = true, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(12) };
    private string _session = ReadSession();
    private DateTimeOffset _retryAt;
    private readonly SemaphoreSlim _visitorGate = new(1);
    private bool _visitorInitialized;
    private long _sessionRevision;
    private readonly object _audioLock = new();
    private readonly Dictionary<(string Video, int Page, long Session), (MediaStream[] Tracks, DateTimeOffset Until)> _audioCache = [];
    public long SessionRevision => Interlocked.Read(ref _sessionRevision);

    public string Id => MediaIdentity.Bilibili;
    public string Name => "B 站";
    public bool HasSession => _session.Length > 0;
    public bool CanSearch => true;
    public IReadOnlyList<QualityOption> Qualities { get; } =
        [new("30216", "AAC 64 kbps"), new("30232", "AAC 132 kbps"), new("30280", "AAC 高码率")];

    public async Task<TrackPage> SearchAsync(string query, int page, CancellationToken ct)
    {
        string target = query.Trim();
        if (BiliVideoLink().Match(target) is { Success: true } link)
            target = link.Groups[1].Value;
        if (VideoId().IsMatch(target))
        {
            var parts = await GetPartsAsync(target, ct);
            return new(parts, false);
        }

        await InitializeVisitorAsync(ct);
        var data = await GetApiAsync("/x/web-interface/search/type", ct,
            ("keyword", query), ("page", page.ToString(CultureInfo.InvariantCulture)), ("search_type", "video"));
        var tracks = data.Get("result").Rows().Select(row => MapTrack(row)).OfType<TrackItem>()
            .DistinctBy(row => row.ItemId).ToList();
        int pages = (int)Math.Clamp(data.Int("numPages"), 0, 999999);
        return new(tracks, tracks.Count > 0 && page < pages, TotalPages: pages);
    }

    private Task<JsonElement> GetVideoAsync(string videoId, CancellationToken ct)
    {
        if (!VideoId().IsMatch(videoId)) throw new InvalidDataException("B 站视频编号无效");
        var parameter = videoId.StartsWith("av", StringComparison.OrdinalIgnoreCase)
            ? ("aid", videoId[2..]) : ("bvid", "BV" + videoId[2..]);
        return GetApiAsync("/x/web-interface/view", ct, parameter);
    }

    public async Task<List<TrackItem>> GetPartsAsync(string videoId, CancellationToken ct) =>
        ReadParts(await GetVideoAsync(videoId, ct));

    private static List<TrackItem> ReadParts(JsonElement video)
    {
        var pages = video.Get("pages").Rows().ToArray();
        return (pages.Length > 0
            ? pages.Select(part => MapTrack(video, part, pages.Length > 1))
            : [MapTrack(video)]).OfType<TrackItem>().ToList();
    }

    public async Task<BilibiliCollection> GetCollectionAsync(string videoId, bool partsOnly, CancellationToken ct)
    {
        var video = await GetVideoAsync(videoId, ct);
        ct.ThrowIfCancellationRequested();
        return ReadCollection(video, partsOnly);
    }

    internal static BilibiliCollection ReadCollection(JsonElement video, bool partsOnly = false)
    {
        string owner = video.Get("owner").Str("name");
        var season = video.Get("ugc_season");
        if (partsOnly || season.Int("id") == 0)
        {
            var parts = ReadParts(video);
            if (parts.Count == 0) throw new InvalidDataException("这个视频暂无可用分 P");
            if (!partsOnly && parts.Count < 2) throw new InvalidDataException("这个视频未收录在合集中");
            return new("parts_" + video.Str("bvid"), video.Str("title"), owner, parts[0].CoverUrl, parts);
        }

        string title = season.Str("title", "B 站合集");
        var tracks = new List<TrackItem>();
        var seen = new HashSet<string>();
        // The sections and their episodes are already in the uploader's order.
        foreach (var episode in season.Get("sections").Rows().SelectMany(section => section.Get("episodes").Rows()))
        {
            var arc = episode.Get("arc");
            string bv = episode.Str("bvid", arc.Str("bvid"));
            var pages = episode.Get("pages").Rows().ToArray();
            if (pages.Length == 0) pages = [episode.Get("page")];
            foreach (var page in pages)
            {
                var song = MapTrack(arc, page, pages.Length > 1, bv);
                if (song == null || !seen.Add(song.ItemId)) continue;
                string name = episode.Str("title", song.OriginalTitle);
                if (string.IsNullOrWhiteSpace(name)) name = bv;
                song.Name = pages.Length > 1 ? page.Str("part", name) : name;
                if (song.OriginalTitle.Length == 0) song.OriginalTitle = name;
                song.Artists = song.Uploader = arc.Get("author").Str("name", arc.Get("owner").Str("name", owner));
                if (song.BilibiliCid == 0 && pages.Length == 1) song.BilibiliCid = episode.Int("cid");
                song.Album = title;
                tracks.Add(song);
            }
        }
        if (tracks.Count == 0) throw new InvalidDataException("这个合集暂无可用视频");
        return new("season_" + season.Int("id"), title, owner, NormalizeUrl(season.Str("cover")) ?? tracks[0].CoverUrl, tracks);
    }

    public Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct) =>
        ResolveAsync(track, quality, ct, forceRefresh: false);

    internal async Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct, bool forceRefresh)
    {
        var (entries, error) = await GetAudioTracksAsync(track, ct, forceRefresh);
        return entries.FirstOrDefault(media => media.ActualQuality == quality) ??
            entries.FirstOrDefault() ?? new(null, Error: error);
    }

    public string QualityLabel(string id) => Qualities.FirstOrDefault(option => option.Id == id)?.Name ?? $"音轨 {id}";

    public async Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct)
    {
        var (entries, _) = await GetAudioTracksAsync(track, ct, forceRefresh: false);
        return entries.Reverse().Select(media => media.ActualQuality).OfType<string>().Distinct()
            .Select(id => new QualityOption(id, QualityLabel(id))).ToArray();
    }

    private async Task<(MediaStream[] Entries, string? Error)> GetAudioTracksAsync(TrackItem track, CancellationToken ct, bool forceRefresh)
    {
        ct.ThrowIfCancellationRequested();
        var key = (track.ExternalId, track.BilibiliPage, SessionRevision);
        lock (_audioLock)
        {
            if (forceRefresh) _audioCache.Remove(key);
            else if (_audioCache.TryGetValue(key, out var hit) && hit.Until > DateTimeOffset.UtcNow)
                return (hit.Tracks, null);
        }
        var part = track.BilibiliCid > 0 ? track :
            (await GetPartsAsync(track.ExternalId, ct)).FirstOrDefault(p => p.BilibiliPage == track.BilibiliPage);
        if (part is not { BilibiliCid: > 0 }) return ([], "找不到视频分 P");
        var data = await GetApiAsync("/x/player/playurl", ct, ("bvid", part.ExternalId),
            ("cid", part.BilibiliCid.ToString(CultureInfo.InvariantCulture)), ("fnval", "16"));
        if (data.Bool("is_preview") || data.Int("is_preview") == 1) return ([], "该视频仅提供试看");
        var rows = data.Get("dash").Get("audio").Rows().OrderByDescending(row => row.Int("bandwidth")).ToArray();
        var available = new List<MediaStream>();
        foreach (var row in rows)
        {
            var urls = new[] { row.Str("baseUrl"), row.Str("base_url") }
                .Concat(row.Get("backupUrl").Rows().Concat(row.Get("backup_url").Rows()).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? ""))
                .Select(NormalizeUrl).OfType<string>().Where(IsBilibiliCdn).Distinct(StringComparer.Ordinal).ToArray();
            if (urls.Length == 0) continue;
            string? stamp = new Uri(urls[0]).Query.TrimStart('?').Split('&')
                .FirstOrDefault(part => part.StartsWith("deadline=", StringComparison.Ordinal));
            DateTimeOffset? expiry = long.TryParse(stamp?[9..], out long unix) && unix is > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds(unix) : null;
            available.Add(new(urls[0], row.Int("id").ToString(CultureInfo.InvariantCulture),
                Headers: new Dictionary<string, string> { ["Referer"] = Website, ["User-Agent"] = UserAgent },
                Expires: expiry, BackupUrls: urls.Skip(1).ToArray(), BilibiliCdn: true));
        }
        if (available.Count == 0) return ([], "B 站未返回可播放音轨，请检查账号权限");
        var entries = available.ToArray();
        var until = DateTimeOffset.UtcNow.AddMinutes(4);
        foreach (var media in entries)
            if (media.Expires is { } expires && expires.AddSeconds(-20) < until) until = expires.AddSeconds(-20);
        lock (_audioLock)
        {
            if (key.Item3 == SessionRevision)
            {
                if (_audioCache.Count >= 32) _audioCache.Remove(_audioCache.MinBy(pair => pair.Value.Until).Key);
                _audioCache[key] = (entries, until);
            }
        }
        return (entries, null);
    }

    public async Task<(string Key, string Url)> CreateQrAsync(CancellationToken ct)
    {
        using var response = await SourceHttp.SendAsync(_client, Passport + "generate", ct);
        var data = await ReadDataAsync(response, ct);
        var key = data.Str("qrcode_key");
        var url = NormalizeUrl(data.Str("url"));
        if (key.Length == 0 || url == null || new Uri(url).Host is not ("account.bilibili.com" or "passport.bilibili.com"))
            throw new InvalidDataException("B 站未返回有效的登录二维码");
        return (key, url);
    }

    public async Task<int> PollQrAsync(string key, CancellationToken ct)
    {
        using var response = await SourceHttp.SendAsync(_client,
            Passport + "poll?qrcode_key=" + Uri.EscapeDataString(key), ct);
        var data = await ReadDataAsync(response, ct);
        int code = (int)data.Int("code", -1);
        if (code != 0) return code;
        var cookies = new CookieContainer();
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
            {
                try { cookies.SetCookies(new Uri(Passport), value); }
                catch (CookieException) { }
            }
        var source = cookies.GetCookies(new Uri(Passport));
        string session = string.Join("; ", source.Cast<Cookie>()
            .Where(c => c.Name is "SESSDATA" or "DedeUserID" or "bili_jct" or "sid")
            .Select(c => c.Name + "=" + c.Value));
        if (string.IsNullOrWhiteSpace(source["SESSDATA"]?.Value))
            throw new InvalidDataException("二维码已确认，但 B 站未返回登录会话");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(MediaIdentity.DataDirectory);
        string staging = SessionFile + ".new";
        try
        {
            File.WriteAllBytes(staging, ProtectedData.Protect(Encoding.UTF8.GetBytes(session), null, DataProtectionScope.CurrentUser));
            File.Move(staging, SessionFile, overwrite: true);
        }
        finally { File.Delete(staging); }
        _session = session;
        Interlocked.Increment(ref _sessionRevision);
        return 0;
    }

    public async Task<UserProfile> GetProfileAsync(CancellationToken ct)
    {
        if (!HasSession) return new();
        try
        {
            var data = await GetApiAsync("/x/web-interface/nav", ct);
            return new UserProfile { UserId = data.Bool("isLogin") ? data.Int("mid") : 0,
                Nickname = data.Str("uname"), AvatarUrl = NormalizeUrl(data.Str("face")) ?? "" };
        }
        catch (InvalidOperationException error) when (error.Data["code"] is -101L) { return new(); }
    }

    public void Logout()
    {
        File.Delete(SessionFile);
        _session = "";
        Interlocked.Increment(ref _sessionRevision);
    }

    private async Task InitializeVisitorAsync(CancellationToken ct)
    {
        if (_visitorInitialized) return;
        await _visitorGate.WaitAsync(ct);
        try
        {
            if (_visitorInitialized) return;
            using var request = new HttpRequestMessage(HttpMethod.Get, Website);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using var response = await _apiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            _visitorInitialized = response.IsSuccessStatusCode;
        }
        finally { _visitorGate.Release(); }
    }

    private async Task<JsonElement> GetApiAsync(string path, CancellationToken ct, params (string Name, string Value)[] parameters)
    {
        if (DateTimeOffset.UtcNow < _retryAt)
            throw new InvalidOperationException("B 站暂时限制了请求，请稍后重试");
        string query = string.Join('&', parameters.Select(pair => pair.Name + "=" + Uri.EscapeDataString(pair.Value)));
        using var request = new HttpRequestMessage(HttpMethod.Get, Gateway + path + "?" + query);
        request.Headers.Referrer = new Uri(Website);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (HasSession) request.Headers.TryAddWithoutValidation("Cookie", _session);
        using var response = await _apiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadDataAsync(response, ct);
    }

    private async Task<JsonElement> ReadDataAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if ((int)response.StatusCode is 412 or 429)
        {
            BackOff(response);
            throw new InvalidOperationException("B 站暂时限制了请求，请稍后重试");
        }
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await SourceHttp.ReadTextAsync(response.Content, 4 * 1024 * 1024, ct));
        long code = doc.RootElement.Int("code", -1);
        if (code != 0)
        {
            if (code is -352 or -412 or -509) BackOff(response);
            var error = new InvalidOperationException($"B 站返回错误（{code}）{doc.RootElement.Str("message")}");
            error.Data["code"] = code;
            throw error;
        }
        var data = doc.RootElement.Get("data");
        return data.ValueKind == JsonValueKind.Undefined ? default : data.Clone();
    }

    private void BackOff(HttpResponseMessage response)
    {
        _retryAt = response.Headers.RetryAfter?.Date ??
            DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30));
    }

    private static TrackItem? MapTrack(JsonElement video, JsonElement part = default, bool multiPart = false, string? episodeBv = null)
    {
        var bv = episodeBv ?? video.Str("bvid");
        if (!VideoId().IsMatch(bv) || !bv.StartsWith("BV", StringComparison.OrdinalIgnoreCase)) return null;
        int page = (int)part.Int("page", 1);
        bv = "BV" + bv[2..];
        string itemId = $"{bv}:{page}";
        string raw = WebUtility.HtmlDecode(SearchHighlights().Replace(video.Str("title"), ""));
        var uploader = video.Get("owner").Str("name", video.Str("author"));
        long fallbackDuration = TimeSpan.TryParseExact(video.Str("duration"), ["m\\:ss", "mm\\:ss", "h\\:mm\\:ss"], CultureInfo.InvariantCulture, out var duration)
            ? (long)duration.TotalSeconds : 0;
        return new TrackItem
        {
            Id = MediaIdentity.ToQueueId(MediaIdentity.Bilibili, itemId),
            Source = MusicSource.Bilibili, ProviderId = MediaIdentity.Bilibili, ItemId = itemId, ExternalId = bv,
            BilibiliPage = page, BilibiliCid = part.Int("cid", video.Int("cid")),
            OriginalTitle = raw, Uploader = uploader, Name = multiPart ? part.Str("part", raw) : raw,
            Artists = uploader, Album = multiPart ? raw : "",
            DurationMs = 1000 * Math.Clamp(part.Int("duration", video.Int("duration", fallbackDuration)), 0, 86400),
            CoverUrl = NormalizeUrl(video.Str("pic")) ?? NormalizeUrl(part.Str("first_frame")) ?? ""
        };
    }

    private static string? NormalizeUrl(string value)
    {
        if (value.StartsWith("//")) value = "https:" + value;
        if (value.StartsWith("http://")) value = "https://" + value[7..];
        return SourceHttp.TryUri(value, out var uri) ? uri.AbsoluteUri : null;
    }

    internal static bool IsBilibiliCdn(string url) => SourceHttp.TryUri(url, out var uri) &&
        (uri.Host.EndsWith(".bilivideo.com", StringComparison.Ordinal) || uri.Host.EndsWith(".bilivideo.cn", StringComparison.Ordinal));

    private static string ReadSession()
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SessionFile), null, DataProtectionScope.CurrentUser)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException) { return ""; }
    }

    public void Dispose()
    {
        _client.Dispose();
        _apiClient.Dispose();
    }

    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36";
    [GeneratedRegex(@"^(?:BV[A-Za-z0-9]{10}|av[0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex VideoId();
    [GeneratedRegex(@"^https?://(?:www\.)?bilibili\.com/video/([^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex BiliVideoLink();
    [GeneratedRegex(@"</?em(?:\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex SearchHighlights();
}

internal static class SourceJson
{
    public static JsonElement Get(this JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var result) ? result : default;
    public static IEnumerable<JsonElement> Rows(this JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : [];
    public static string Str(this JsonElement value, string key, string fallback = "") =>
        value.Get(key) is { ValueKind: JsonValueKind.String } s && s.GetString() is { Length: > 0 } text ? text : fallback;
    public static long Int(this JsonElement value, string key, long fallback = 0) =>
        value.Get(key) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var result) ? result : fallback;
    public static bool Bool(this JsonElement value, string key) => value.Get(key).ValueKind == JsonValueKind.True;
    public static double Number(this JsonElement value, string key) =>
        value.Get(key) is { ValueKind: JsonValueKind.Number } number && number.TryGetDouble(out var result) ? result : 0;
}
