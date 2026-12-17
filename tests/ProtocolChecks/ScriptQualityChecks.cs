using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class ScriptQualityChecks
{
    internal static async Task RunAsync(Action<bool, string> check, CancellationToken ct)
    {
        var root = Directory.CreateTempSubdirectory("DDMusic-qualities-");
        try
        {
            int requests = 0;
            ScriptRegistry Reload() => new(root.FullName, async (request, token) =>
            {
                if (request.Method != "inspect") requests++;
                // Match ScriptHost.CallAsync's conversion of worker errors without starting a child process.
                try { return await ScriptHost.ExecuteAsync(request, token); }
                catch (Jint.Runtime.JavaScriptException ex) { throw new InvalidOperationException(ex.Message, ex); }
            });
            var registry = Reload();
            async Task<ScriptPlugin> Import(string code)
            {
                var file = Path.Combine(root.FullName, "quality.js");
                await File.WriteAllTextAsync(file, code, ct);
                return await registry.ImportAsync(file, ct);
            }

            var resolver = await Import("""
                /**
                 * @name Dynamic
                 */
                const {on, send, features} = window.lx;
                on('request', ({info:{type,musicInfo}}) => {
                  if (musicInfo.name === 'limited' && type === 'Ultra+') return '';
                  if (musicInfo.name === 'busy') throw new Error('429');
                  return { url: 'https://example.org/' + type, quality: type === 'fx' ? 'flac' : type };
                });
                send('inited', {sources:{
                  tx:{actions:['musicUrl'],qualitys:['128k','320k','flac'],
                    qualities: features.musicUrlObject ? [
                      {id:'128k',name:'标准'},'320k','flac',{id:'Ultra+',name:'母带',priority:60},
                      {type:'fx',name:'环绕',priority:99,auto:false},'auto','', 'fx'
                    ] : []},
                  kg:{actions:['musicUrl'],qualitys:['flac','128k','320k','NewType']}
                }});
                """);
            registry = Reload();
            var tx = registry.FindCatalogue("tx")!;
            var track = new TrackItem
            {
                ProviderId = tx.Id, Source = MusicSource.Script, ResolverId = resolver.Id,
                ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "tx", lxMusicInfo = new
                    { songmid = "mid", types = new[] { new { type = "128k" }, new { type = "flac" } } } })
            };
            var defaults = await tx.GetDefaultQualitiesAsync(ct);
            var available = await tx.GetTrackQualitiesAsync(track, ct) ?? [];
            check(defaults.Select(q => q.Id).SequenceEqual(["128k", "320k", "flac", "Ultra+", "fx"]) &&
                available.Select(q => q.Id).SequenceEqual(["128k", "flac", "Ultra+", "fx"]) &&
                tx.QualityLabel("Ultra+") == "母带" && available[^1].ManualOnly && requests == 0,
                "LX persisted labels and priorities, keeps custom tiers without requesting streams");
            var best = await tx.ResolveAsync(track, "auto", ct);
            check(best.ActualQuality == "Ultra+" && best.Url == "https://example.org/Ultra+" && requests == 1,
                "auto uses highest ranked non-effect tier without probing the list");
            var manual = await tx.ResolveAsync(track, "fx", ct);
            check(manual.Url == "https://example.org/fx" && manual.ActualQuality == "flac",
                "manual ID reaches the script and reported quality is independent of the requested one");
            check((await tx.ResolveAsync(track, "320k", ct)).ActualQuality == "128k",
                "missing legacy tiers still respect the preferred bitrate ceiling");
            track.Name = "limited";
            requests = 0;
            check((await tx.ResolveAsync(track, "Ultra+", ct, strict: true)).Url == null && requests == 1,
                "a manual switch never silently opens another tier");
            check((await tx.ResolveAsync(track, "auto", ct)).ActualQuality == "flac" && requests == 3,
                "unavailable custom tier tries one catalogue-backed alternative for ordinary playback");
            track.Name = "busy";
            check((await tx.ResolveAsync(track, "auto", ct)).Url == null && requests == 4,
                "a rate limit does not trigger another quality request");
            track.ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "tx", lxMusicInfo = new { songmid = "x" } });
            check((await tx.GetTrackQualitiesAsync(track, ct))?.Count == defaults.Count,
                "LX falls back to platform options when song metadata is missing");
            track.Name = "limited";
            check((await tx.ResolveAsync(track, "auto", ct)).ActualQuality == "flac",
                "a missing extended tier can fall back when catalogue metadata is unavailable");
            track.Name = "normal";
            track.ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "tx", qualities = new[] { "flac", "fx" },
                lxMusicInfo = new { songmid = "x" } });
            check((await tx.GetTrackQualitiesAsync(track, ct))!.Select(q => q.Id).SequenceEqual(["flac", "fx"]) &&
                (await tx.ResolveAsync(track, "auto", ct)).ActualQuality == "flac",
                "explicit per-song lists are authoritative in both the menu and the resolver");

            var legacy = await Import("""
                /**
                 * @name Legacy
                 */
                lx.on('request', ({info:{type}}) => 'http://example.org/' + type);
                lx.send('inited', {sources:{tx:{actions:['musicUrl'],qualitys:['flac','128k','320k']}}});
                """);
            string oldKey = registry.ForTrack(track)!.PreferenceKey;
            registry.SetEnabled(legacy, true);
            var other = registry.FindCatalogue("tx")!;
            check(oldKey != other.PreferenceKey && registry.ForTrack(track)!.PreferenceKey == other.PreferenceKey &&
                registry.ForTrack(track)!.QualityLabel("Ultra+") != "母带" &&
                (await registry.ForTrack(track)!.ResolveAsync(track, "auto", ct)).Url == "http://example.org/flac",
                "an old saved resolver cannot bypass the enabled script for quality labels, preferences or playback");
            track.ResolverId = null;
            track.ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "tx", lxMusicInfo = new { songmid = "x" } });
            var legacyStream = await other.ResolveAsync(track, "auto", ct);
            check(legacyStream.Url == "http://example.org/flac" && legacyStream.ActualQuality == null,
                "legacy LX string replies never fabricate a confirmed quality");
            track.ProviderData = JsonSerializer.SerializeToElement(new { lxSource = "tx", lxMusicInfo = new { songmid = "x",
                qualitys = new[] { "320k", "128k" } } });
            check((await other.GetTrackQualitiesAsync(track, ct))!.Select(q => q.Id).SequenceEqual(["128k", "320k"]),
                "legacy LX string track arrays limit ordinary quality options");
            registry.Plugins[^1] = registry.EnabledSource! with { LxQualityOptions = null, LxQualities = new() { ["tx"] = ["128k", "320k"] } };
            check((await other.ResolveAsync(track, "Ultra+", ct)).Url == "http://example.org/320k",
                "old index format and a stale foreign preference cannot send unsupported types");

            var native = await Import("""
                module.exports = {
                  id: 'native', name: 'native', apiVersion: 1,
                  qualities: ['low', {id:'studio',name:'录音室',priority:90}, {id:'fx',auto:false}],
                  getMediaSource(song, quality) {return {url:'https://example.org/'+quality, quality};}
                };
                """);
            registry.SetEnabled(native, true);
            var own = registry.Find(native.Id)!;
            check(registry.EnabledLx == null && registry.ForTrack(track) == null,
                "enabling native JS disables LX playback even for saved tracks");
            var item = new TrackItem { ProviderId = native.Id, Source = MusicSource.Script };
            check((await own.GetTrackQualitiesAsync(item, ct))?.Count == 3 &&
                (await own.ResolveAsync(item, "auto", ct)).ActualQuality == "studio",
                "native JS source defaults work without per-song metadata");
            item.ProviderData = JsonSerializer.SerializeToElement(new { qualities = new[] { "studio" } });
            check((await own.GetTrackQualitiesAsync(item, ct))?.Single().Name == "录音室" &&
                (await own.ResolveAsync(item, "fx", ct, strict: true)).Url == null,
                "native per-track choices inherit source labels and exclude unavailable tiers");
        }
        finally { root.Delete(recursive: true); }
    }
}
