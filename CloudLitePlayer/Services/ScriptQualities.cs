using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudLitePlayer.Services;

internal static class ScriptQualities
{
    // The bundled catalogues can attest to these tiers only. Other IDs belong to the script.
    private static readonly Dictionary<string, QualityOption> CatalogueTiers = new(StringComparer.Ordinal)
    {
        ["128k"] = new("128k", "MP3 128 kbps", 10),
        ["320k"] = new("320k", "MP3 320 kbps", 20),
        ["flac"] = new("flac", "FLAC 无损", 30),
        ["flac24bit"] = new("flac24bit", "FLAC 24-bit", 40)
    };

    internal static bool ValidId(string id) => id.Length is > 0 and <= 128 &&
        id != MediaIdentity.DefaultQuality && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);

    internal static string Label(string id) => CatalogueTiers.GetValueOrDefault(id)?.Name ?? id;
    private static int Rank(QualityOption option) =>
        option.Priority ?? CatalogueTiers.GetValueOrDefault(option.Id)?.Priority ?? 0;

    internal static QualityOption[] Legacy(IEnumerable<string> ids) => ids.Where(ValidId).Distinct()
        .Select(id => new QualityOption(id, Label(id)))
        .OrderBy(q => CatalogueTiers.GetValueOrDefault(q.Id)?.Priority ?? int.MaxValue).ToArray();

    internal static QualityOption[] Read(JsonElement array, IReadOnlyList<QualityOption>? defaults = null)
    {
        List<QualityOption> result = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var value in array.Rows())
        {
            string id = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.Str("id", value.Str("type"));
            if (!ValidId(id) || !seen.Add(id)) continue;
            var inherited = defaults?.FirstOrDefault(q => q.Id == id);
            var name = value.Str("name", value.Str("label")).Trim();
            if (name.Length is 0 or > 100 || name.Any(char.IsControl)) name = inherited?.Name ?? id;
            int? priority = value.Get("priority") is { ValueKind: JsonValueKind.Number } rank && rank.TryGetInt32(out int i)
                ? i : inherited?.Priority;
            bool manual = value.Bool("manualOnly") || value.Get("auto").ValueKind == JsonValueKind.False ||
                inherited?.ManualOnly == true;
            result.Add(new(id, name, priority, manual));
        }
        return result.ToArray();
    }

    internal static QualityOption[] ReadPlatform(JsonElement platform)
    {
        var ids = platform.Get("qualitys");
        var details = platform.Get("qualities");
        if (details.ValueKind != JsonValueKind.Array && ids.Rows().All(v => v.ValueKind == JsonValueKind.String))
            return Legacy(ids.Rows().Select(v => v.GetString()!));
        return Read(details).Concat(Read(ids)).DistinctBy(q => q.Id)
            .Select(q => q.Name == q.Id ? q with { Name = Label(q.Id) } : q).ToArray();
    }

    internal static JsonElement TrackList(JsonElement data) => data.Get("qualities") is { ValueKind: JsonValueKind.Array } list
        ? list : data.Get("lxMusicInfo").Get("qualities");

    internal static bool HasExplicitList(JsonElement data) => TrackList(data).ValueKind == JsonValueKind.Array;

    internal static QualityOption[] ForLxTrack(JsonElement data, JsonObject types, QualityOption[] declared)
    {
        // An explicit per-song list is exhaustive. Legacy types only describe catalogue files.
        var exact = TrackList(data);
        if (exact.ValueKind == JsonValueKind.Array)
            return Read(exact, declared).Where(q => declared.Length == 0 || declared.Any(d => d.Id == q.Id)).ToArray();
        if (declared.Length == 0) return Legacy(types.Select(pair => pair.Key));
        if (!types.Any(pair => CatalogueTiers.ContainsKey(pair.Key))) return declared;
        return declared.Where(q => !CatalogueTiers.ContainsKey(q.Id) || types.ContainsKey(q.Id)).ToArray();
    }

    internal static QualityOption? Best(IEnumerable<QualityOption> choices) =>
        choices.Where(q => !q.ManualOnly).MaxBy(Rank);

    internal static QualityOption? Fallback(QualityOption[] choices, JsonObject types, string attempted)
    {
        var confirmed = Best(choices.Where(q => types.ContainsKey(q.Id)));
        if (confirmed != null || CatalogueTiers.ContainsKey(attempted)) return confirmed;
        return Best(choices.Where(q => CatalogueTiers.ContainsKey(q.Id)));
    }

    internal static bool CanRetry(string? error) => error == null ||
        !new[] { "401", "403", "429", "502", "503", "504", "超时", "频繁", "网络", "限流", "登录", "密钥",
            "API Key", "稍后", "timeout", "unauthorized", "forbidden", "rate limit" }
        .Any(s => error.Contains(s, StringComparison.OrdinalIgnoreCase));

    internal static QualityOption? Select(QualityOption[] choices, string? preferred)
    {
        if (preferred == null) return Best(choices);
        if (choices.FirstOrDefault(q => q.Id == preferred) is { } exact) return exact;
        // Preserve the old bitrate ceiling when changing to a song with fewer encodings.
        if (CatalogueTiers.TryGetValue(preferred, out var target) &&
            Best(choices.Where(q => Rank(q) <= target.Priority)) is { } lower) return lower;
        return Best(choices);
    }
}
