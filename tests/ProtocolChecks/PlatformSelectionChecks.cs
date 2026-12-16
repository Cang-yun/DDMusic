using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class PlatformSelectionChecks
{
    internal static async Task RunAsync(Action<bool, string> check, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("DDMusic-platforms-");
        try
        {
            ScriptRegistry Reload() => new(root.FullName, ScriptHost.ExecuteAsync);
            var scripts = Reload();
            async Task<ScriptPlugin> Import(string name, params string[] ids)
            {
                var path = Path.Combine(root.FullName, "fixture.js");
                var fields = string.Join(",", ids.Select(id => id + ": { actions:['musicUrl'], qualitys:['128k'] }"));
                await File.WriteAllTextAsync(path, $$"""
                    /**
                     * @name {{name}}
                     */
                    const { EVENT_NAMES, on, send } = window.lx;
                    on(EVENT_NAMES.request, async () => 'https://example.org/test.mp3');
                    send(EVENT_NAMES.inited, { sources: { {{fields}} } });
                    """, ct);
                return await scripts.ImportAsync(path, ct);
            }

            var first = await Import("甲", "kw", "tx", "kg", "qs");
            var other = await Import("乙", "kw", "tx", "mg");
            scripts = Reload();
            check(scripts.EnabledLxPlatforms().SequenceEqual(["kw", "tx", "kg", "qs"]),
                "scripts with no platform preferences start fully selected");
            var kw = scripts.FindCatalogue("kw")!;
            scripts.SetSelectedLxPlatforms(first.Id, ["kg", "qs"]);
            scripts.SetSelectedLxPlatforms(other.Id, ["tx"]);
            scripts = Reload();
            check(scripts.FindCatalogue("kw") == null && scripts.Find(kw.Id) == null &&
                  scripts.Providers().Select(p => p.CataloguePlatform).SequenceEqual(["kg", "qs"]),
                "the search catalogue and direct source lookup respect stored selections");
            check(scripts.MatchSources().Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                    .SequenceEqual([("kg", (string?)null), ("tx", other.Id)]),
                "repair and imports only match selected searchable platforms on each active or alternate script");
            check(scripts.MatchSources(pinResolver: true).Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                    .SequenceEqual([("kg", first.Id)]),
                "the platform picker includes only checked searchable platforms from the current resolver");
            check(scripts.ForTrack(new TrackItem { ProviderId = kw.Id, Source = MusicSource.Script }) != null,
                "unchecking a platform alone does not invalidate saved songs");
            scripts.ActiveLxResolverId = other.Id;
            check(scripts.MatchSources(pinResolver: true).Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                    .SequenceEqual([("tx", other.Id)]),
                "changing current resolver also changes explicit playlist matching targets");
            check(scripts.EnabledLxPlatforms().SequenceEqual(["tx"]) &&
                  scripts.MatchSources().Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                      .SequenceEqual([("tx", (string?)null), ("kg", first.Id)]),
                "switching the current resolver preserves independent platform choices");
            scripts.SetEnabled(other, false);
            var updated = await Import("甲", "kg", "tx", "kw", "qs", "wy");
            check(updated.SelectedLxPlatforms.SequenceEqual(["kg", "qs", "wy"]) &&
                  scripts.MatchSources().Select(s => s.Provider.CataloguePlatform).SequenceEqual(["kg", "wy"]),
                "updates preserve opt-outs by ID, include new platforms, and respect script disablement");
            scripts.SetSelectedLxPlatforms(first.Id, []);
            scripts = Reload();
            check(!scripts.EnabledLxPlatforms().Any() && !scripts.MatchSources().Any(),
                "an explicit empty selection survives restart and does not fall back to all platforms");
            scripts.SetSelectedLxPlatforms(first.Id, updated.LxSources!);
            scripts.SetEnabled(other, true);
            scripts = Reload();
            check(scripts.EnabledLxPlatforms().Count() == 5 && scripts.Plugins.Single(p => p.Id == other.Id)
                  .SelectedLxPlatforms.SequenceEqual(["tx"]), "selecting all does not reset another script's preferences");
        }
        finally { root.Delete(recursive: true); }
    }
}
