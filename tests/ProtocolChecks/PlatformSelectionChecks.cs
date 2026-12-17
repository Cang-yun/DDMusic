using System.IO;
using System.Text.Json;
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
            check(first.Enabled && !other.Enabled && scripts.Plugins.Count(p => p.Enabled) == 1 &&
                scripts.EnabledSource?.Id == first.Id, "another import does not override the only enabled script");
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
                    .SequenceEqual([("kg", (string?)null)]),
                "repair and imports never fall back to another script");
            check(scripts.MatchSources(pinResolver: true).Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                    .SequenceEqual([("kg", first.Id)]),
                "the platform picker includes only checked searchable platforms from the current resolver");
            check(scripts.ForTrack(new TrackItem { ProviderId = kw.Id, Source = MusicSource.Script }) != null,
                "unchecking a platform alone does not invalidate saved songs");
            scripts.SetEnabled(other, true);
            scripts = Reload();
            check(scripts.Plugins.Count(p => p.Enabled) == 1 && scripts.EnabledSource?.Id == other.Id,
                "enabling a script disables the previous script in the saved index");
            check(scripts.MatchSources(pinResolver: true).Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                    .SequenceEqual([("tx", other.Id)]),
                "changing current resolver also changes explicit playlist matching targets");
            check(scripts.EnabledLxPlatforms().SequenceEqual(["tx"]) &&
                  scripts.MatchSources().Select(s => (s.Provider.CataloguePlatform, s.Resolver))
                      .SequenceEqual([("tx", (string?)null)]),
                "switching the enabled source preserves independent platform choices");
            scripts.SetEnabled(other, false);
            scripts = Reload();
            check(scripts.EnabledSource == null && !scripts.MatchSources().Any() && !scripts.Providers().Any(),
                "turning the last script off keeps every script disabled after restart");
            var updated = await Import("甲", "kg", "tx", "kw", "qs", "wy");
            check(!updated.Enabled && scripts.EnabledSource == null, "updating a disabled script leaves it disabled");
            scripts.SetEnabled(updated, true);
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
            check(scripts.EnabledLxPlatforms().SequenceEqual(["tx"]) && scripts.Plugins.Single(p => p.Id == first.Id)
                  .SelectedLxPlatforms.Count() == 5 && scripts.Plugins.Single(p => p.Id == other.Id)
                  .SelectedLxPlatforms.SequenceEqual(["tx"]), "selecting all does not reset another script's preferences");

            var index = Path.Combine(root.FullName, "index.json");
            await File.WriteAllTextAsync(index, JsonSerializer.Serialize(scripts.Plugins.Select(p => p with { Enabled = true })), ct);
            var old = AppSettingsService.DeserializeSettings(JsonSerializer.Serialize(new { ActiveLxResolverId = other.Id }));
            scripts = new ScriptRegistry(root.FullName, ScriptHost.ExecuteAsync, old);
            check(scripts.EnabledSource?.Id == other.Id && scripts.Plugins.Count(p => p.Enabled) == 1 &&
                old.LegacyResolverId == null && Reload().EnabledSource?.Id == other.Id &&
                !JsonSerializer.Serialize(old).Contains("ActiveLxResolverId"), "migration retains the previous resolver as the only enabled source");
            scripts.Remove(other);
            scripts = Reload();
            check(scripts.Plugins.Count == 1 && scripts.EnabledSource == null && !scripts.MatchSources().Any(),
                "deleting the enabled source never activates a different script");
        }
        finally { root.Delete(recursive: true); }
    }
}
