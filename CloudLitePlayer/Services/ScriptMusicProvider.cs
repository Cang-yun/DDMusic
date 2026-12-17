using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed record ScriptPlugin(string Id, string Name, string Version, string[] Methods,
    QualityOption[] Qualities, bool Lx = false, bool Enabled = true, string[]? LxSources = null, string? ImportUrl = null)
{
    public bool Supports(string method) => !Lx && Methods.Contains(method);
    // A saved track can still use its original resolver when hidden from search and repair.
    public bool Resolves(string platform) => Enabled && Lx && LxSources?.Contains(platform) == true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? DisabledLxPlatforms { get; init; }
    public bool IsPlatformSelected(string platform) => SelectedLxPlatforms.Contains(platform);
    [JsonIgnore] public IEnumerable<string> SelectedLxPlatforms =>
        (LxSources ?? []).Where(platform => DisabledLxPlatforms?.Contains(platform) != true);
    // Older installs persisted only the string IDs in LxQualities.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? LxQualities { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, QualityOption[]>? LxQualityOptions { get; init; }
    [JsonIgnore] public string? CataloguePlatform { get; init; }
}

internal sealed record MatchSource(ScriptMusicProvider Provider, string? Resolver);

internal sealed class ScriptRegistry
{
    private const string CataloguePrefix = "ddmusic-lx-";
    private static readonly Dictionary<string, ScriptPlugin> Catalogues = new()
    {
        ["kw"] = Catalogue("kw", "酷我"), ["kg"] = Catalogue("kg", "酷狗"),
        ["wy"] = Catalogue("wy", "网易云"), ["tx"] = Catalogue("tx", "QQ 音乐"),
        ["mg"] = Catalogue("mg", "咪咕"), ["qs"] = Catalogue("qs", "汽水")
    };
    private static readonly Lazy<string> CatalogueScript = new(() =>
    {
        using var stream = typeof(ScriptRegistry).Assembly.GetManifestResourceStream("DDMusic.LxCatalogue.js")
            ?? throw new InvalidOperationException("缺少洛雪配套曲库脚本");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });
    private readonly string _directory;
    private readonly Func<ScriptHost.Request, CancellationToken, Task<JsonElement>> _runScript;
    private string IndexFile => Path.Combine(_directory, "index.json");
    public List<ScriptPlugin> Plugins { get; private set; }
    public LxMusicResolver LxPlayback { get; }
    public ScriptPlugin? EnabledSource => Plugins.FirstOrDefault(p => p.Enabled);
    public ScriptPlugin? EnabledLx => EnabledSource is { Lx: true } plugin ? plugin : null;

    public ScriptRegistry(string? directory = null, Func<ScriptHost.Request, CancellationToken, Task<JsonElement>>? runScript = null,
        AppSettings? legacySettings = null)
    {
        LxPlayback = new(this);
        _directory = directory ?? Path.Combine(MediaIdentity.DataDirectory, "plugins");
        _runScript = runScript ?? ((request, ct) => ScriptHost.CallAsync(request, ct));
        try { Plugins = JsonSerializer.Deserialize<List<ScriptPlugin>>(File.ReadAllText(IndexFile)) ?? []; }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { Plugins = []; }
        Plugins = Plugins.Where(plugin => IsId(plugin.Id) && !plugin.Id.StartsWith(CataloguePrefix, StringComparison.Ordinal))
            .DistinctBy(p => p.Id).ToList();
        var enabled = Plugins.Where(p => p.Enabled).ToList();
        if (enabled.Count > 1)
        {
            // Preserve the old explicit choice first. Never turn a disabled script on during migration.
            var keep = enabled.FirstOrDefault(p => p.Id == legacySettings?.LegacyResolverId)
                ?? enabled.FirstOrDefault(p => p.Id == legacySettings?.BrowseProvider)
                ?? enabled.FirstOrDefault(p => p.Lx) ?? enabled[0];
            Plugins = WithEnabled(keep.Id);
            try { Commit(Plugins); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticLogger.Warn("Sources", "音源选择迁移未能写入，下次启动重试");
                return;
            }
        }
        if (legacySettings != null) legacySettings.LegacyResolverId = null;
    }

    public async Task<ScriptPlugin> ImportAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > ScriptHost.MaxSourceBytes)
            throw new InvalidDataException("插件文件超过 1 MB");
        string code = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        return await ImportCodeAsync(code, Path.GetFileNameWithoutExtension(path), null, ct);
    }

    public async Task<ScriptPlugin> ImportFromUrlAsync(string address, CancellationToken ct)
    {
        if (!SourceHttp.TryUri(address.Trim(), out var uri))
            throw new InvalidDataException("请输入完整的 HTTPS 脚本网址");

        using var client = SourceHttp.CreateClient();
        string code = await DownloadScriptAsync(client, uri, ct);
        string filename = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
        return await ImportCodeAsync(code, filename.Length == 0 ? uri.Host : filename, uri.AbsoluteUri, ct);
    }

    internal static async Task<string> DownloadScriptAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            using var response = await SourceHttp.SendAsync(client, uri.AbsoluteUri, deadline.Token,
                headers: new Dictionary<string, string> { ["User-Agent"] = "DDMusic/1.1" });
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException($"下载音源失败（HTTP {(int)response.StatusCode}）");
            if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/xhtml+xml")
                throw new InvalidDataException("网址返回了网页，请填写 JS 脚本的直接链接");
            string code = (await SourceHttp.ReadTextAsync(response.Content, ScriptHost.MaxSourceBytes, deadline.Token))
                .TrimStart('\uFEFF');
            if (string.IsNullOrWhiteSpace(code) || code.TrimStart().StartsWith('<'))
                throw new InvalidDataException("网址未返回有效的 JS 脚本");
            return code;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("下载音源超时");
        }
        catch (HttpRequestException error)
        {
            throw new InvalidOperationException("无法连接音源网址，请检查链接或网络", error);
        }
    }

    private async Task<ScriptPlugin> ImportCodeAsync(string code, string fallbackName, string? importUrl, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(code) > ScriptHost.MaxSourceBytes)
            throw new InvalidDataException("插件文件超过 1 MB");
        var result = await _runScript(new(code, "inspect", null), ct);
        bool lx = result.Bool("lx");
        string id = result.Str("id");
        string name = result.Str("name");
        string version = result.Str("version");
        string[] methods = result.Get("methods").Rows().Select(row => row.GetString() ?? "").ToArray();
        string[] lxSources = [];
        Dictionary<string, QualityOption[]>? lxQualities = null;
        if (lx)
        {
            name = Regex.Match(code, @"(?m)^\s*\*\s*@name\s+([^\r\n]+)").Groups[1].Value.Trim();
            version = Regex.Match(code, @"(?m)^\s*\*\s*@version\s+([^\r\n]+)").Groups[1].Value.Trim();
            name = name.Length > 0 ? name : fallbackName;
            id = "lx-" + ((ulong)MediaIdentity.ToQueueId("lx", name)).ToString("x");
            lxQualities = ReadLxCapabilities(result);
            lxSources = lxQualities.Keys.ToArray();
            if (lxSources.Length == 0) throw new InvalidDataException("洛雪脚本没有声明可用的取链能力");
        }
        else if (!IsId(id) || id == MediaIdentity.Bilibili || id.StartsWith(CataloguePrefix, StringComparison.Ordinal) ||
                 id.StartsWith("lx-", StringComparison.Ordinal) ||
                 name.Trim().Length == 0 || result.Int("apiVersion") != 1 ||
                 !methods.Any(method => method is "search" or "getPlaylist" or "importPlaylist" or "getMediaSource" or "searchLyrics"))
        {
            throw new InvalidDataException("需要有效的 id、名称和 apiVersion 1，以及搜索、歌单、播放或歌词检索方法");
        }
        var qualities = ReadQualityOptions(result.Get("qualities"));
        var existing = Plugins.FirstOrDefault(p => p.Id == id);
        var plugin = new ScriptPlugin(id, name.Trim()[..Math.Min(name.Trim().Length, 80)], version,
            methods, qualities, lx, existing?.Enabled ?? (EnabledSource == null), lxSources, importUrl ?? existing?.ImportUrl)
        {
            LxQualityOptions = lxQualities,
            DisabledLxPlatforms = existing?.DisabledLxPlatforms
        };

        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_directory);
        string codePath = CodePath(id);
        string? oldCode = File.Exists(codePath) ? File.ReadAllText(codePath) : null;
        List<ScriptPlugin> next = [.. Plugins.Select(p => p.Id == id ? plugin : p)];
        if (existing == null) next.Add(plugin);
        ReplaceFile(codePath, code);
        try { ReplaceFile(IndexFile, JsonSerializer.Serialize(next)); }
        catch
        {
            if (oldCode == null) File.Delete(codePath);
            else ReplaceFile(codePath, oldCode);
            throw;
        }
        Plugins = next;
        return plugin;
    }

    private List<ScriptPlugin> WithEnabled(string? id) => Plugins.Select(p =>
        p.Enabled == (p.Id == id) ? p : p with { Enabled = p.Id == id }).ToList();

    public void SetEnabled(ScriptPlugin plugin, bool enabled)
    {
        var current = Plugins.FirstOrDefault(p => p.Id == plugin.Id) ?? throw new InvalidOperationException("音源已移除");
        if (current.Enabled == enabled) return;
        // One atomic index write, including the previously enabled source.
        Commit(WithEnabled(enabled ? current.Id : null));
    }

    public void SetSelectedLxPlatforms(string pluginId, IEnumerable<string> selected)
    {
        var current = Plugins.FirstOrDefault(p => p.Id == pluginId && p.Lx)
            ?? throw new InvalidOperationException("音源已移除");
        // Store exclusions so older indexes and newly declared platforms default to selected.
        string[] disabled = (current.LxSources ?? []).Except(selected, StringComparer.Ordinal).ToArray();
        var updated = current with { DisabledLxPlatforms = disabled.Length == 0 ? null : disabled };
        Commit(Plugins.Select(p => p.Id == pluginId ? updated : p).ToList());
    }

    public void Remove(ScriptPlugin plugin)
    {
        Commit(Plugins.Where(p => p.Id != plugin.Id).ToList());
        File.Delete(CodePath(plugin.Id));
    }

    public ScriptMusicProvider? Find(string id)
    {
        if (id.StartsWith(CataloguePrefix, StringComparison.Ordinal)) return FindCatalogue(id[CataloguePrefix.Length..]);
        return EnabledSource is { Lx: false } plugin && plugin.Id == id ? new(this, plugin) : null;
    }

    public ScriptMusicProvider? FindCatalogue(string platform) => Catalogues.TryGetValue(platform, out var catalogue) &&
        EnabledLx?.IsPlatformSelected(platform) == true ? new(this, catalogue) : null;

    public IEnumerable<string> EnabledLxPlatforms() => EnabledLx?.SelectedLxPlatforms ?? [];

    internal ScriptMusicProvider? ForTrack(TrackItem track)
    {
        if (!track.ProviderId.StartsWith(CataloguePrefix, StringComparison.Ordinal)) return Find(track.ProviderId);
        var platform = track.ProviderId[CataloguePrefix.Length..];
        if (!Catalogues.TryGetValue(platform, out var catalogue)) return null;
        return EnabledLx?.Resolves(platform) == true ? new(this, catalogue) : null;
    }

    internal IEnumerable<MatchSource> MatchSources(bool pinResolver = false)
    {
        foreach (var provider in Providers().Where(p => p.CanSearch && p.CataloguePlatform != "qs"))
            yield return new(provider, pinResolver && provider.CataloguePlatform != null ? EnabledLx?.Id : null);
    }

    private readonly Dictionary<string, (ScriptPlugin Plugin, Task<Dictionary<string, QualityOption[]>> Inspection)> _lxInspections = new();

    public async Task<QualityOption[]> GetLxQualitiesAsync(ScriptPlugin plugin, string platform, CancellationToken ct)
    {
        if (plugin.LxQualityOptions is { } saved) return saved.GetValueOrDefault(platform) ?? [];
        if (plugin.LxQualities is { } old) return ScriptQualities.Legacy(old.GetValueOrDefault(platform) ?? []);

        // Old registries retained only the platform IDs. Read the existing script once to recover its quality list.
        Task<Dictionary<string, QualityOption[]>> inspection;
        lock (_lxInspections)
        {
            if (!_lxInspections.TryGetValue(plugin.Id, out var pending) || !ReferenceEquals(pending.Plugin, plugin) ||
                pending.Inspection.IsFaulted || pending.Inspection.IsCanceled)
            {
                pending = (plugin, InspectLxAsync(plugin));
                _lxInspections[plugin.Id] = pending;
            }
            inspection = pending.Inspection;
        }
        var capabilities = await inspection.WaitAsync(ct);
        return capabilities.GetValueOrDefault(platform) ?? [];
    }

    private async Task<Dictionary<string, QualityOption[]>> InspectLxAsync(ScriptPlugin plugin)
    {
        string path = CodePath(plugin.Id);
        if (new FileInfo(path).Length > ScriptHost.MaxSourceBytes) throw new InvalidDataException("插件文件过大");
        string code = await File.ReadAllTextAsync(path, Encoding.UTF8);
        EnsureEnabled(plugin);
        return ReadLxCapabilities(await _runScript(new(code, "inspect", null), CancellationToken.None));
    }

    private static Dictionary<string, QualityOption[]> ReadLxCapabilities(JsonElement result)
    {
        if (result.Get("sources") is not { ValueKind: JsonValueKind.Object } sources) return [];
        return sources.EnumerateObject().Where(property => IsId(property.Name) &&
                property.Value.Str("type", "music") == "music" && property.Value.Get("actions").Rows()
                    .Any(action => action.ValueKind == JsonValueKind.String && action.GetString() == "musicUrl"))
            .DistinctBy(property => property.Name).Take(32).ToDictionary(property => property.Name,
                property => ScriptQualities.ReadPlatform(property.Value));
    }

    public static string PlatformName(string platform) => Catalogues.TryGetValue(platform, out var catalogue)
        ? catalogue.Name : platform;

    // Read-only metadata, independent of the user's enabled playback platforms.
    internal ScriptMusicProvider AlbumCatalogue => new(this, Catalogues["tx"]);

    public static IEnumerable<string> CatalogueIds() => Catalogues.Values.Select(plugin => plugin.Id);

    public IEnumerable<ScriptMusicProvider> Providers()
    {
        foreach (string platform in EnabledLxPlatforms())
            if (FindCatalogue(platform) is { } catalogue) yield return catalogue;
        if (EnabledSource is { Lx: false } plugin) yield return new ScriptMusicProvider(this, plugin);
    }

    // Lyric lookup only needs catalogue metadata. It must not expose new playback sources
    // in the sidebar or require an LX URL resolver when playing Bilibili videos.
    internal IEnumerable<ScriptMusicProvider> LyricProviders()
    {
        foreach (string platform in new[] { "kw", "kg", "mg" })
            yield return new(this, Catalogues[platform]);
        foreach (var provider in Providers())
            if (provider.CataloguePlatform is "wy" or "tx" || provider.CanSearchLyrics)
                yield return provider;
    }

    public async Task<JsonElement> InvokeAsync(ScriptPlugin plugin, string method, CancellationToken ct, params object?[] args)
    {
        if (plugin.CataloguePlatform is { } platform)
        {
            object?[] arguments = [.. args, platform];
            return await _runScript(new(CatalogueScript.Value, method, arguments), ct);
        }

        // A menu or an async page may still hold a provider created before a switch.
        EnsureEnabled(plugin);
        string path = CodePath(plugin.Id);
        if (new FileInfo(path).Length > ScriptHost.MaxSourceBytes) throw new InvalidDataException("插件文件过大");
        var code = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
        EnsureEnabled(plugin);
        var result = await _runScript(new(code, method, args, plugin.Lx), ct);
        EnsureEnabled(plugin);
        return result;
    }

    private void EnsureEnabled(ScriptPlugin plugin)
    {
        if (EnabledSource?.Id != plugin.Id) throw new InvalidOperationException("音源已切换或停用");
    }

    private static bool IsId(string id) => Regex.IsMatch(id, @"^[a-z0-9][a-z0-9._-]{0,59}$");
    internal static QualityOption[] ReadQualityOptions(JsonElement options) => ScriptQualities.Read(options);

    private static ScriptPlugin Catalogue(string platform, string name) => new(CataloguePrefix + platform, name, "1.0",
        platform == "qs" ? ["search"] : ["search", "getCharts", "getChart"],
        []) { CataloguePlatform = platform };
    private string CodePath(string id) => Path.Combine(_directory, id + ".js");
    private void Commit(List<ScriptPlugin> next)
    {
        Directory.CreateDirectory(_directory);
        ReplaceFile(IndexFile, JsonSerializer.Serialize(next));
        Plugins = next;
    }

    private static void ReplaceFile(string path, string content)
    {
        string staging = path + ".new";
        try
        {
            File.WriteAllText(staging, content);
            File.Move(staging, path, overwrite: true);
        }
        finally { File.Delete(staging); }
    }
}

internal sealed class ScriptMusicProvider(ScriptRegistry registry, ScriptPlugin plugin) : IMusicProvider
{
    public string Id => plugin.Id;
    public string Name => plugin.Name;
    public string? CataloguePlatform => plugin.CataloguePlatform;
    private ScriptPlugin? Resolver => registry.EnabledLx;
    public string PreferenceKey => CataloguePlatform != null && Resolver is { } resolver ? Id + "/" + resolver.Id : Id;
    public IReadOnlyList<QualityOption> Qualities => plugin.Qualities;
    public bool CanSearch => plugin.Supports("search");
    public bool CanLoadPlaylist => plugin.Supports("getPlaylist") || plugin.Supports("importPlaylist");
    public bool CanSearchLyrics => plugin.Supports("searchLyrics");
    public bool CanDiscover => plugin.Supports("getCharts") && plugin.Supports("getChart");

    public async Task<IReadOnlyList<MusicChart>> GetChartsAsync(CancellationToken ct) => !CanDiscover ? [] :
        (await registry.InvokeAsync(plugin, "getCharts", ct)).Rows()
        .Select(row => new MusicChart(row.Str("id"), row.Str("name")))
        .Where(chart => chart.Id.Length is > 0 and <= 128 && chart.Name.Length is > 0 and <= 80)
        .DistinctBy(chart => chart.Id).Take(20).ToArray();

    public async Task<TrackPage> LoadChartAsync(string id, int page, CancellationToken ct) =>
        ReadPage(await registry.InvokeAsync(plugin, "getChart", ct, id, Math.Max(1, page)), Math.Max(1, page));

    public string QualityLabel(string id) => CataloguePlatform is { } platform
        ? Resolver?.LxQualityOptions?.GetValueOrDefault(platform)?.FirstOrDefault(q => q.Id == id)?.Name
            ?? ScriptQualities.Label(id)
        : Qualities.FirstOrDefault(q => q.Id == id)?.Name ?? id;

    public string TrackQualityLabel(TrackItem track, string id)
    {
        var song = ScriptQualities.TrackList(track.ProviderData.GetValueOrDefault());
        var declared = song.Rows().FirstOrDefault(q => q.Str("id", q.Str("type")) == id);
        return declared.Str("name", declared.Str("label", QualityLabel(id)));
    }

    public Task<IReadOnlyList<QualityOption>> GetDefaultQualitiesAsync(CancellationToken ct) =>
        CataloguePlatform is { } platform
            ? registry.LxPlayback.GetDefaultQualitiesAsync(platform, ct)
            : Task.FromResult(Qualities);

    public Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct)
    {
        var data = track.ProviderData.GetValueOrDefault();
        if (CataloguePlatform != null && data.Str("lxSource").Length > 0)
            return registry.LxPlayback.GetTrackQualitiesAsync(track, ct);
        IReadOnlyList<QualityOption>? available = data.Get("qualities") is { ValueKind: JsonValueKind.Array } declared
            ? ScriptQualities.Read(declared, Qualities)
            : Qualities.Count > 0 ? Qualities : null;
        return Task.FromResult<IReadOnlyList<QualityOption>?>(available);
    }

    public async Task<TrackPage> SearchAsync(string query, int page, CancellationToken ct) =>
        ReadPage(await registry.InvokeAsync(plugin, "search", ct, query, page), page);

    public async Task<TrackPage> LoadPlaylistAsync(string id, int page, CancellationToken ct)
    {
        if (page == 1 && plugin.Methods.Contains("importPlaylist") && Uri.TryCreate(id, UriKind.Absolute, out _))
        {
            var imported = await registry.InvokeAsync(plugin, "importPlaylist", ct, id);
            if (imported.ValueKind != JsonValueKind.Null) return ReadPage(imported, page);
        }
        return ReadPage(await registry.InvokeAsync(plugin, "getPlaylist", ct, id, page), page);
    }

    public Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct) =>
        ResolveAsync(track, quality, ct, strict: false);

    internal async Task<MediaStream> ResolveAsync(TrackItem track, string quality, CancellationToken ct, bool strict)
    {
        var info = new
        {
            id = track.ItemId, title = track.Name, artist = track.Artists, track.Album,
            duration = track.DurationMs / 1000.0, artwork = track.CoverUrl, data = track.ProviderData
        };
        string? requested = quality == MediaIdentity.DefaultQuality ? null : quality;
        var result = new MediaStream(null, Error: "此音源未提供播放地址");
        if (plugin.Supports("getMediaSource"))
        {
            var available = await GetTrackQualitiesAsync(track, ct);
            string? type = requested;
            if (available != null)
            {
                if (type != null && !available.Any(q => q.Id == type))
                {
                    if (strict) return new(null, Error: "当前歌曲不支持所选音质");
                    type = null;
                }
                // Keep the v1 null = auto contract unless the script opts into ranking.
                if (type == null && available.Any(q => q.Priority.HasValue || q.ManualOnly))
                {
                    type = ScriptQualities.Best(available)?.Id;
                    if (type == null) return new(null, Error: "请手动选择音质");
                }
            }
            result = ReadStream(await registry.InvokeAsync(plugin, "getMediaSource", ct, info, type));
            if (result.Url != null || (strict && requested != null)) return result;
            if (type != null)
            {
                var fallback = ReadStream(await registry.InvokeAsync(plugin, "getMediaSource", ct, info, null));
                if (fallback.Url != null) return fallback;
            }
        }

        return CataloguePlatform == null || track.ProviderData.GetValueOrDefault().Str("lxSource").Length == 0 ? result :
            await registry.LxPlayback.ResolveAsync(track, requested, ct, strict);
    }

    internal static MediaStream ReadStream(JsonElement value, string? lxPlatform = null)
    {
        string url = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.Str("url");
        if ((lxPlatform != null && url.Length > 2048) || !SourceHttp.TryUri(url.Trim(), out var uri, allowHttp: lxPlatform != null))
            return new(null, Error: lxPlatform == null ? "插件没有返回可播放的 HTTPS 地址" : "洛雪脚本没有返回有效的 HTTP 或 HTTPS 播放地址");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (value.Get("headers") is { ValueKind: JsonValueKind.Object } declared)
            foreach (var property in declared.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString() is { } header && SourceHttp.IsMediaHeader(property.Name, header))
                    headers[property.Name] = header;
        DateTimeOffset? expires = DateTimeOffset.TryParse(value.Str("expiresAt"), out var expiration) ? expiration : null;
        string quality = value.Str("quality");
        return new(uri.AbsoluteUri, ScriptQualities.ValidId(quality) ? quality : null,
            Headers: headers.Count > 0 ? headers : null, Expires: expires, LxPlatform: lxPlatform);
    }

    public async Task<LyricText?> GetLyricsAsync(TrackItem track, CancellationToken ct)
    {
        if (plugin.Supports("getLyric"))
        {
            try
            {
                var result = await registry.InvokeAsync(plugin, "getLyric", ct, new
                {
                    id = track.ItemId, title = track.Name, artist = track.Artists, track.Album,
                    duration = track.DurationMs / 1000.0, data = track.ProviderData
                });
                if (ReadLyric(result) is { } lyric && LrcParser.Parse(lyric.Lyric).Count > 0)
                    return lyric;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        return await CatalogueLyrics.GetAsync(track, ct);
    }

    public async Task<IReadOnlyList<LyricCandidate>> SearchLyricsAsync(LyricQuery query, CancellationToken ct)
    {
        if (!CanSearchLyrics) return [];
        var result = await registry.InvokeAsync(plugin, "searchLyrics", ct, query);
        return result.Rows().Take(25).Select(value => ReadLyric(value) is { } lyric
            ? new LyricCandidate(value.Str("title"), value.Str("artist"), value.Number("duration"), lyric, Name, value.Str("version"))
            : null).OfType<LyricCandidate>().ToList();
    }

    internal async Task<(List<TrackItem> Songs, int Total)> AlbumPageAsync(string mid, int offset, CancellationToken ct)
    {
        if (CataloguePlatform != "tx") throw new InvalidOperationException("无法读取专辑");
        var page = await registry.InvokeAsync(plugin, "getAlbum", ct, mid, offset);
        int total = checked((int)page.Int("total"));
        var songs = page.Get("tracks").Rows().Select(MapTrack).OfType<TrackItem>().ToList();
        if (total is < 1 or > 5000 || songs.Count == 0 || songs.Count != page.Get("tracks").GetArrayLength())
            throw new InvalidDataException("专辑曲目不完整，请重试");
        return (songs, total);
    }

    private TrackPage ReadPage(JsonElement result, int page)
    {
        var rows = result.ValueKind == JsonValueKind.Array ? result : result.Get("tracks");
        var tracks = rows.Rows().Take(250).Select(MapTrack).OfType<TrackItem>().DistinctBy(track => track.ItemId).ToList();
        int pages = (int)Math.Clamp(result.Int("totalPages"), 0, 999999);
        bool more = result.Get("hasMore").ValueKind is JsonValueKind.True or JsonValueKind.False
            ? result.Bool("hasMore") : page < pages;
        return new(tracks, tracks.Count > 0 && more, result.Str("title"), pages > 0 ? pages : null);
    }

    private TrackItem? MapTrack(JsonElement value)
    {
        string id = value.Str("id");
        string title = value.Str("title");
        if (id.Length is 0 or > 512 || title.Length is 0 or > 500) return null;
        var data = value.Get("data");
        return new TrackItem
        {
            Id = MediaIdentity.ToQueueId(Id, id), Source = MusicSource.Script, ProviderId = Id, ItemId = id,
            Name = title, Artists = value.Str("artist"), Album = value.Str("album"),
            CoverUrl = SourceHttp.TryUri(value.Str("artwork"), out var uri) ? uri.AbsoluteUri : "",
            DurationMs = (long)(Math.Clamp(value.Number("duration"), 0, 86400) * 1000),
            ProviderData = data.ValueKind == JsonValueKind.Object && data.GetRawText().Length <= 32768 ? data : null
        };
    }

    private static LyricText? ReadLyric(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.Str("lyric");
        string words = value.Str("lxlyric");
        return text is { Length: > 0 and <= 128000 } ? new(text, value.Str("translation", value.Str("tlyric")),
            WordLyric: words.Length is > 0 and <= 256000 ? words : null) : null;
    }
}
