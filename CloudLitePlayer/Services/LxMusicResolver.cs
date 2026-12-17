using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed class LxMusicResolver(ScriptRegistry registry)
{

    public async Task<IReadOnlyList<QualityOption>> GetDefaultQualitiesAsync(string platform, CancellationToken ct)
    {
        if (registry.EnabledLx is not { } resolver || !resolver.Resolves(platform)) return [];
        return await registry.GetLxQualitiesAsync(resolver, platform, ct);
    }

    public async Task<IReadOnlyList<QualityOption>?> GetTrackQualitiesAsync(TrackItem track, CancellationToken ct)
    {
        string platform = Platform(track);
        if (registry.EnabledLx is not { } resolver || !resolver.Resolves(platform)) return [];
        if (MakeLegacyMusicInfo(track, platform)?["_types"] is not JsonObject types) return null;
        var declared = await registry.GetLxQualitiesAsync(resolver, platform, ct);
        return ScriptQualities.ForLxTrack(track.ProviderData.GetValueOrDefault(), types, declared);
    }

    public async Task<MediaStream> ResolveAsync(TrackItem track, string? preferred, CancellationToken ct, bool strict = false)
    {
        string platform = Platform(track);
        if (registry.EnabledLx is not { } resolver || !resolver.Resolves(platform))
            return new(null, Error: "当前洛雪音源没有提供此曲目的平台");
        var musicInfo = MakeLegacyMusicInfo(track, platform);
        if (musicInfo == null) return new(null, Error: "缺少洛雪曲目元数据");
        var song = musicInfo["_types"]!.AsObject();
        var declared = await registry.GetLxQualitiesAsync(resolver, platform, ct);
        var choices = ScriptQualities.ForLxTrack(track.ProviderData.GetValueOrDefault(), song, declared);
        var selected = ScriptQualities.Select(choices, preferred);
        // Only scripts with no quality information at all need the original LX default.
        string? type = selected?.Id;
        if (type == null && declared.Length == 0 && song.Count == 0 && choices.Length == 0 &&
            !ScriptQualities.HasExplicitList(track.ProviderData.GetValueOrDefault()))
            type = preferred ?? "128k";
        if (type == null || (strict && preferred != null && type != preferred))
            return new(null, Error: "当前歌曲不支持所选音质");

        var stream = await RequestAsync(type);
        // An extended tier may be advertised for the whole platform without being on this song.
        // Try at most one ordinary tier on playback. A manual switch must stay exact.
        if (stream.Url == null && !(strict && preferred != null) && !song.ContainsKey(type) &&
            ScriptQualities.CanRetry(stream.Error) &&
            ScriptQualities.Fallback(choices, song, type) is { } fallback)
            return await RequestAsync(fallback.Id);
        return stream;

        async Task<MediaStream> RequestAsync(string quality)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var link = await registry.InvokeAsync(resolver, "musicUrl", ct, new
                {
                    source = platform, action = "musicUrl", info = new { type = quality, musicInfo }
                });
                return ScriptMusicProvider.ReadStream(link, platform);
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or JsonException)
            {
                return new(null, Error: error.Message);
            }
        }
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
        foreach (var entry in qualities)
        {
            var detail = entry as JsonObject;
            if ((detail?["type"] ?? detail?["id"] ?? entry) is not JsonValue value ||
                !value.TryGetValue(out string? type) || !ScriptQualities.ValidId(type)) continue;
            qualityMap[type] ??= new JsonObject { ["size"] = detail?["size"]?.DeepClone(), ["hash"] = detail?["hash"]?.DeepClone() };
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
