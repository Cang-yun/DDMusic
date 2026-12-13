using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed class LxMusicResolver(ScriptRegistry registry)
{

    private static readonly QualityOption[] KnownQualities =
        [new("flac24bit", "FLAC 24-bit"), new("flac", "FLAC 无损"), new("320k", "MP3 320 kbps"), new("128k", "MP3 128 kbps")];
    private static readonly string[] QualityOrder = KnownQualities.Select(option => option.Id).ToArray();


    internal static string QualityLabel(string id) => KnownQualities.FirstOrDefault(option => option.Id == id)?.Name ?? id;

    public async Task<IReadOnlyList<QualityOption>> GetDefaultQualitiesAsync(string platform, CancellationToken ct)
    {
        if (registry.ActiveLxResolver is not { } resolver || !resolver.Resolves(platform)) return [];
        return ToOptions(await registry.GetLxQualitiesAsync(resolver, platform, ct));
    }

    public async Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct)
    {
        string platform = Platform(track);
        if (Resolver(track) is not { } resolver || !resolver.Resolves(platform)) return [];
        if (MakeLegacyMusicInfo(track, platform)?["_types"] is not JsonObject { Count: > 0 } song) return null;
        var supported = await registry.GetLxQualitiesAsync(resolver, platform, ct);
        return ToOptions(song.Select(quality => quality.Key).Where(id => supported.Length == 0 || supported.Contains(id)));
    }

    private static QualityOption[] ToOptions(IEnumerable<string> ids)
    {
        var available = ids.ToArray();
        return QualityOrder.Reverse().Where(available.Contains).Concat(available.Except(QualityOrder))
            .Select(id => new QualityOption(id, QualityLabel(id))).ToArray();
    }

    public async Task<MediaStream> ResolveAsync(TrackItem track, string? preferred, CancellationToken ct)
    {
        string platform = Platform(track);
        var resolver = Resolver(track);
        if (platform.Length == 0 || resolver?.Resolves(platform) != true)
            return new(null, Error: "当前洛雪音源没有提供此曲目的平台");

        return await RequestAsync(resolver, track, platform, preferred, ct);
    }

    private ScriptPlugin? Resolver(TrackItem track) =>
        registry.Plugins.FirstOrDefault(p => p.Id == track.ResolverId && p.Resolves(Platform(track))) ?? registry.ActiveLxResolver;

    private async Task<MediaStream> RequestAsync(ScriptPlugin resolver, TrackItem track, string platform, string? preferred, CancellationToken ct)
    {
        var musicInfo = MakeLegacyMusicInfo(track, platform);
        if (musicInfo == null) return new(null, Error: "缺少洛雪曲目元数据");
        try
        {
            var supported = await registry.GetLxQualitiesAsync(resolver, platform, ct);
            string type = SelectQuality(preferred, supported, musicInfo["_types"]!.AsObject());
            var link = await registry.InvokeAsync(resolver, "musicUrl", ct, new
            {
                source = platform, action = "musicUrl", info = new { type, musicInfo }
            });
            if (link.ValueKind == JsonValueKind.String && link.GetString() is { Length: > 0 and <= 2048 } url &&
                SourceHttp.TryUri(url.Trim(), out var uri, allowHttp: true))
                return new(uri.AbsoluteUri, LxPlatform: platform);
            return new(null, Error: "洛雪脚本没有返回有效的 HTTP 或 HTTPS 播放地址");
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or JsonException)
        {
            return new(null, Error: error.Message);
        }
    }

    private static string SelectQuality(string? preferred, string[] supported, JsonObject songQualities)
    {
        // LX treats the configured tier as a ceiling and intersects the catalogue and script capabilities.
        int start = preferred == null ? 0 : Array.IndexOf(QualityOrder, preferred);
        if (start < 0 || (supported.Length == 0 && songQualities.Count == 0)) return preferred ?? "128k";
        foreach (var type in QualityOrder.Skip(start))
            if ((supported.Length == 0 || supported.Contains(type)) && (songQualities.Count == 0 || songQualities.ContainsKey(type)))
                return type;
        return "128k";
    }

    private static JsonObject? MakeLegacyMusicInfo(TrackItem track, string platform)
    {
        var stored = track.ProviderData.GetValueOrDefault().Get("lxMusicInfo");
        if (stored.ValueKind != JsonValueKind.Object || JsonNode.Parse(stored.GetRawText()) is not JsonObject info) return null;

        info["source"] = platform;
        info["name"] ??= track.Name;
        info["singer"] ??= track.Artists;
        info["songmid"] ??= info["id"]?.DeepClone() ?? JsonValue.Create(track.ItemId);
        info["albumName"] ??= track.Album;
        info["albumId"] ??= "";
        info["interval"] ??= $"{track.DurationMs / 60000}:{track.DurationMs / 1000 % 60:00}";
        info["img"] ??= track.CoverUrl;
        info["typeUrl"] ??= new JsonObject();
        var qualityMap = info["_types"] as JsonObject ?? info["_qualitys"]?.DeepClone() as JsonObject ?? new JsonObject();
        var qualities = info["types"] as JsonArray ?? info["qualitys"]?.DeepClone() as JsonArray ?? new JsonArray();
        foreach (var entry in qualities.OfType<JsonObject>())
        {
            if (entry["type"] is not JsonValue value || !value.TryGetValue(out string? type) || string.IsNullOrEmpty(type)) continue;
            qualityMap[type] ??= new JsonObject { ["size"] = entry["size"]?.DeepClone(), ["hash"] = entry["hash"]?.DeepClone() };
        }
        if (qualities.Count == 0)
            foreach (var (type, entry) in qualityMap)
                qualities.Add(new JsonObject { ["type"] = type, ["size"] = (entry as JsonObject)?["size"]?.DeepClone(),
                    ["hash"] = (entry as JsonObject)?["hash"]?.DeepClone() });
        if (!ReferenceEquals(info["types"], qualities)) info["types"] = qualities;
        if (!ReferenceEquals(info["_types"], qualityMap)) info["_types"] = qualityMap;
        return info;
    }



    private static string Platform(TrackItem track) => track.ProviderData.GetValueOrDefault().Str("lxSource");

}
