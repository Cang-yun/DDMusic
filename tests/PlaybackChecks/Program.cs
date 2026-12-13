using System.Reflection;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;

internal static class Program
{
    private static int _checks;
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        _checks++;
        Console.WriteLine($"PASS {name}");
    }

    private static object Gate(BassGaplessEngine engine) => typeof(BassGaplessEngine)
        .GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
    private static int Handle(BassGaplessEngine engine, string name) => (int)typeof(BassGaplessEngine)
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(engine)!;
    private static TrackItem Track(long id, MusicSource source = MusicSource.Bilibili) => new() { Id = id, Source = source, ProviderId = source == MusicSource.Bilibili ? "bilibili" : "script", Name = "fixture", DurationMs = 100000 };

    [STAThread]
    public static void Main()
    {
        RunEngineChecks().GetAwaiter().GetResult();
        ServiceChecks.Run(Check);
        MergeChecks.Run(Check);
        ReconnectChecks.Run(Check);
        Console.WriteLine($"PlaybackChecks passed: {_checks}");
    }

    private static async Task RunEngineChecks()
    {
        await PreparationRetries();
        KeysAndRevisions();
        await NormalCommitRace(dispose: false);
        await NormalCommitRace(dispose: true);
        await HotCommitCancellation();
        await NativePreloadIdentityAndSession();
    }

    private static async Task PreparationRetries()
    {
        var revisions = new PlaybackRevisions();
        var quality = "standard";
        long session = 10;
        int resolves = 0, downloads = 0;
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PlaybackCacheKey Capture() => new(MusicSource.Bilibili, 1, quality, revisions.Get("bilibili"), "bilibili", session);
        var pending = PlaybackPreparation.PrepareAsync(Capture,
            (key, _) => { resolves++; return Task.FromResult(new PlaybackResolution(key, $"https://fixture/{key.Quality}", key.Quality)); },
            async (value, _) =>
            {
                downloads++;
                if (downloads == 1) { downloading.SetResult(); await release.Task; }
                return value with { Url = $"local-{value.Key.Quality}-{value.Key.SessionRevision}" };
            }, key => revisions.IsCurrent(key) && key.SessionRevision == session, CancellationToken.None);
        await downloading.Task;
        quality = "lossless";
        revisions.Advance("bilibili");
        release.SetResult();
        var result = await pending;
        Check(resolves == 2 && downloads == 2 && result.Key.Quality == "lossless",
            "production preparation re-resolves and re-downloads when quality changes during initial buffer");

        resolves = downloads = 0;
        var rotated = await PlaybackPreparation.PrepareAsync(Capture,
            (key, _) => { resolves++; return Task.FromResult(new PlaybackResolution(key, "https://fixture/audio")); },
            (value, _) => { if (++downloads == 1) session++; return Task.FromResult(value); },
            key => revisions.IsCurrent(key) && key.SessionRevision == session, CancellationToken.None);
        Check(resolves == 2 && downloads == 2 && rotated.Key.SessionRevision == session,
            "production preparation ignores old-session download before delayed session event");
    }

    private static void KeysAndRevisions()
    {
        var revisions = new PlaybackRevisions();
        var bili = new PlaybackCacheKey(MusicSource.Bilibili, 42, "high", 0, "bilibili");
        var script = new PlaybackCacheKey(MusicSource.Script, 42, "high", 0, "example");
        var files = new Dictionary<PlaybackCacheKey, BufferedPlayback>
        {
            [bili] = new("bilibili", "standard"), [script] = new("script", "high")
        };
        Check(files[bili].ActualQuality == "standard" && !files.ContainsKey(bili with { Quality = "lossless" }),
            "buffer identity retains actual quality and separates requested quality");
        revisions.Advance("example");
        Check(revisions.IsCurrent(bili) && !revisions.IsCurrent(script), "plugin revisions preserve Bilibili prefetch");
        revisions.Advance("bilibili");
        Check(!revisions.IsCurrent(bili) && revisions.IsCurrent(script with { SourceRevision = 1 }),
            "Bilibili session change preserves another source");
    }

    private static async Task NormalCommitRace(bool dispose)
    {
        using var engine = new BassGaplessEngine();
        await engine.PlayAsync(Track(1), "initial", true, null, true, CancellationToken.None);
        int initial = Handle(engine, "_currentHandle");
        using var cts = new CancellationTokenSource();
        using var seeking = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var returning = new ManualResetEventSlim();
        Thread? worker = null;
        int created = 0;
        Bass.Seeking = handle =>
        {
            created = handle;
            worker = Thread.CurrentThread;
            seeking.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("seek barrier");
            returning.Set();
        };
        var pending = Task.Run(() => engine.PlayAsync(Track(2), "replacement", true, TimeSpan.FromSeconds(1), true, cts.Token));
        Check(seeking.Wait(TimeSpan.FromSeconds(5)), "decode reaches pre-commit seek barrier");
        var gate = Gate(engine);
        Monitor.Enter(gate);
        try
        {
            release.Set();
            Check(returning.Wait(TimeSpan.FromSeconds(5)) && SpinWait.SpinUntil(() => worker != null &&
                (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(5)), "decoded playback is waiting on final engine lock");
            if (dispose) engine.Dispose(); else cts.Cancel();
        }
        finally { Monitor.Exit(gate); Bass.Seeking = null; }
        bool committed = await pending;
        Check(!committed && !Bass.Attached.ContainsKey(created) && Bass.Freed.ContainsKey(created),
            dispose ? "dispose while waiting prevents attach and frees stale decode" : "cancel while waiting prevents attach and frees stale decode");
        if (!dispose) Check(Handle(engine, "_currentHandle") == initial, "cancelled decode preserves current handle");
    }

    private static async Task HotCommitCancellation()
    {
        using var engine = new BassGaplessEngine();
        await engine.PlayAsync(Track(1), "initial", true, null, true, CancellationToken.None);
        var next = Track(2);
        await engine.PreloadNextAsync(next, "next", true, CancellationToken.None);
        int initial = Handle(engine, "_currentHandle");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        int calls = 0;
        bool Valid()
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("hot barrier");
            }
            return true;
        }
        var pending = Task.Run(() => engine.PlayAsync(next, "next", true, null, true, cts.Token, Valid));
        Check(entered.Wait(TimeSpan.FromSeconds(5)), "hot play passes first token check before cancellation barrier");
        cts.Cancel();
        release.Set();
        Check(!await pending && Handle(engine, "_currentHandle") == initial && engine.HasPreloaded(next),
            "hot swap checks cancellation again inside final lock and preserves valid preload");
    }

    private static async Task NativePreloadIdentityAndSession()
    {
        using var engine = new BassGaplessEngine();
        await engine.PlayAsync(Track(1), "initial", true, null, true, CancellationToken.None);
        long session = 5;
        var key = new PlaybackCacheKey(MusicSource.Bilibili, 42, "exhigh", 0, "bilibili", session);
        var revisions = new PlaybackRevisions();
        var next = Track(42);
        await engine.PreloadNextAsync(next, "next", true, CancellationToken.None, () => revisions.IsCurrent(key) && key.SessionRevision == session);
        Check(engine.HasPreloaded(next) && !engine.HasPreloaded(Track(42, MusicSource.Script)), "native preload differentiates source with same id");
        int stale = Handle(engine, "_nextHandle");
        session++;
        Check(!engine.HasPreloaded(next), "native cache read rejects old session before event delivery");
        typeof(BassGaplessEngine).GetMethod("OnMixtimeTrackEnd", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(engine, new object[] { 0, Handle(engine, "_currentHandle"), 0, IntPtr.Zero });
        Check(!Bass.Attached.ContainsKey(stale) && Bass.Freed.ContainsKey(stale), "native EOF discards stale session instead of promoting preload");

        using var opening = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int opened = 0;
        Bass.Creating = handle => { opened = handle; opening.Set(); if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("open barrier"); };
        key = key with { SessionRevision = session };
        var pending = engine.PreloadNextAsync(next, "new-next", true, CancellationToken.None, () => revisions.IsCurrent(key) && key.SessionRevision == session);
        Check(opening.Wait(TimeSpan.FromSeconds(5)), "native preload opening barrier reached");
        session++;
        release.Set();
        try { Check(!await pending && Bass.Freed.ContainsKey(opened), "session change during decode rejects preload commit and releases handle"); }
        finally { Bass.Creating = null; }
    }
}
