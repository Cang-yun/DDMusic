using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private static async Task CheckSourceWorkersAsync(string path)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var simple = new ScriptHost.Request("""
            globalThis.counter = (globalThis.counter || 0) + 1;
            module.exports = {search() {return globalThis.counter;}};
            """, "search", null);
        var wait = new ScriptHost.Request("""
            module.exports = {search(ms) {return new Promise(done => setTimeout(() => done(7), ms));}};
            """, "search", new[] { 350 });
        int[] Workers()
        {
            var ids = new List<int>();
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
            {
                using (p)
                {
                    try { if (string.Equals(p.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase)) ids.Add(p.Id); }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            return ids.ToArray();
        }
        async Task<int> Query() => (await ScriptHost.CallAsync(simple, ct, path)).GetInt32();
        async Task<int[]> Burst()
        {
            var tasks = Enumerable.Range(0, 3).Select(_ => ScriptHost.CallAsync(wait, ct, path)).ToArray();
            await Task.Delay(150, ct);
            var ids = Workers();
            Check((await Task.WhenAll(tasks)).All(result => result.GetInt32() == 7), "all calls have their own reply");
            return ids;
        }
        Check(Workers().Length == 0, "use a dedicated published executable for worker checks");
        try
        {
            var watch = Stopwatch.StartNew();
            Check(await Query() == 1, "initial state");
            long cold = watch.ElapsedMilliseconds;
            int first = Workers().Single();
            watch.Restart();
            for (int i = 0; i < 10; i++) Check(await Query() == 1, "fresh global object");
            Console.WriteLine($"Cold {cold} ms, 10 warm calls {watch.ElapsedMilliseconds} ms");
            Check(Workers().Single() == first, "sequential calls reuse the worker");
            using var stop = new CancellationTokenSource(100);
            try { await ScriptHost.CallAsync(wait with { Arguments = new[] { 5000 } }, stop.Token, path); throw new Exception("cancellation ignored"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Check(await Query() == 1 && Workers().Single() != first, "late response cannot reach another request");
            Check((await Burst()).Length == 3, "three foreground workers");
            ScriptWorkers.SetBackground(true);
            await Task.Delay(250, ct);
            Check(Workers().Length == 0, "minimizing closes idle workers immediately");
            Check((await Burst()).Length == 1, "background burst is serialized");
            await Task.Delay(1600, ct);
            Check(Workers().Length == 0, "background is idle again");
            ScriptWorkers.SetBackground(false);
            await Query();
            await Task.Delay(12800, ct);
            Check(Workers().Length == 0, "foreground is idle again");
            Console.WriteLine("PASS isolated JS state, cancellation, foreground 3, minimize 0, background 1, idle 0");
        }
        finally { ScriptWorkers.SetBackground(true, stopping: true); }
    }

    private sealed class TimedProbe : HttpMessageHandler
    {
        internal int Requests;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            await Task.Delay(50, ct);
            return new(System.Net.HttpStatusCode.PartialContent) { Content = new ByteArrayContent("fLaC0000000000000"u8.ToArray()) };
        }
    }

    // Exercise the real worker protocol, matching, audio validation and SQLite writes.
    // Only catalogue responses, URL service and CDN latency are simulated.
    private static void RunSourceBenchmark(MainWindow window, string executable)
    {
        var root = Directory.CreateTempSubdirectory("DDMusic-bench-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = deadline.Token;
        try
        {
            using var library = new LocalLibrary(Path.Combine(root.FullName, "library.db"));
            using var transport = new AudioTransport();
            var http = new TimedProbe();
            ((HttpClient)Get(transport, "_client")!).Dispose();
            Set(transport, "_client", new HttpClient(http));
            Set(window, "_audioTransport", transport);
            Set(window, "_library", library);
            Set(window, "_createdPlaylists", new ObservableCollection<PlaylistItem>());
            Set(window, "_playbackRevisions", new PlaybackRevisions());
            Set(window, "_streamCache", new Dictionary<PlaybackCacheKey, (MediaStream Stream, DateTimeOffset Until)>());
            Set(window, "_recentTracks", new List<TrackItem>());
            Set(window, "_checkedSongs", new Dictionary<long, DateTime>());
            Set(window, "_backgroundProbe", new SemaphoreSlim(1));
            int calls = 0;
            var registry = new ScriptRegistry(Path.Combine(root.FullName, "scripts"), (request, token) =>
            {
                if (request.Method == "inspect") return ScriptHost.ExecuteAsync(request, token);
                if (request.Method == "search")
                    request = request with { Code = """
                        module.exports = { async search(q, page, platform) {
                          await new Promise(resolve => setTimeout(resolve, {kw:400,kg:300,tx:100}[platform]));
                          const id = q.split(' ')[0];
                          return platform === 'tx' ? [{id, title:id, artist:'甲', duration:200,
                              data:{lxSource:platform, lxMusicInfo:{songmid:id, types:[{type:'flac'}]}}}] : [];
                        }};
                        """ };
                ++calls;
                return ScriptHost.CallAsync(request, token, executable);
            });
            Set(window, "_scripts", registry);
            var task = MeasureAsync();
            var frame = new DispatcherFrame();
            task.GetAwaiter().OnCompleted(() => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();

            async Task MeasureAsync()
            {
                string path = Path.Combine(root.FullName, "bench.js");
                await File.WriteAllTextAsync(path, """
                    const capabilities = {actions:['musicUrl'], qualitys:['flac']};
                    lx.on('request', async ({info}) => {
                      await new Promise(resolve => setTimeout(resolve, 120));
                      return 'https://example.org/' + info.musicInfo.songmid + '.flac';
                    });
                    lx.send('inited', {sources:{kw:capabilities, kg:capabilities, tx:capabilities}});
                    """, ct);
                await registry.ImportAsync(path, ct);
                var target = registry.MatchSources(true).Single(s => s.Provider.CataloguePlatform == "tx");
                var tracks = Enumerable.Range(1, 13).Select(i => new SharedSong("song"+i, "甲", "", 200000)).ToList();
                var imported = library.Import([new SharedPlaylist("test", tracks)], ImportPolicy.New);
                var remaining = imported.Pending.ToList();
                var watch = Stopwatch.StartNew();
                var check = typeof(MainWindow).GetMethod("CheckSavedTrackAsync", InstanceMembers)!;
                bool ok = await (Task<bool>)check.Invoke(window, [remaining[0], ct, true])!;
                Console.WriteLine($"Single {watch.ElapsedMilliseconds} ms, {calls} calls, {http.Requests} probes");
                Check(ok, "alternate source was persisted");
                remaining.RemoveAt(0);
                calls = http.Requests = 0;
                watch.Restart();
                await window.ReplaceMatchesAsync(remaining, target, (_, _) => { }, ct);
                Console.WriteLine($"Batch {watch.ElapsedMilliseconds} ms, {calls} calls, {http.Requests} probes");
                Check(remaining.Count == 0 && http.Requests == 12 &&
                    library.Tracks(imported.Ids.Single()).Select(t => t.ItemId).SequenceEqual(tracks.Select(t => t.Title)),
                    "all twelve verified matches persisted in order");
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
