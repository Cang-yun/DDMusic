using System.IO;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    private static void CheckPlatformPicker(WindowFixture fixture, ScriptRegistry registry)
    {
        var window = fixture.Window;
        var plugin = registry.Plugins[1];
        var anchor = fixture.Control<Button>("SourcePickerBtn");
        var menu = fixture.Control<StackPanel>("ActionPopupItems");
        var tag = anchor.Tag;
        anchor.Tag = plugin;
        Call(window, "InstalledSourceOptions_Click", anchor, new RoutedEventArgs());
        Check(menu.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b) == "平台管理"),
            "platform management is accessible in the installed script's options");
        fixture.Control<Popup>("ActionPopup").IsOpen = false;
        anchor.Tag = tag;

        var picker = new PlatformPicker(plugin);
        var dialog = picker.CreateDialog();
        LayoutPreview((FrameworkElement)dialog.Content, dialog.Width, 460);
        Check(picker.SelectedPlatforms.Length == 6 && picker.ToggleAll.Content is "全不选",
            "a newly imported script shows each platform checked");
        foreach (var option in picker.Choices.Children.Cast<CheckBox>())
        {
            var box = (Border)option.Template.FindName("Box", option);
            var tick = (System.Windows.Shapes.Path)option.Template.FindName("Tick", option);
            var bounds = tick.RenderedGeometry.Bounds;
            var center = tick.TranslatePoint(new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), box);
            Check(tick.Visibility == Visibility.Visible && bounds.Width > 0 && bounds.Height > 0 &&
                Math.Abs(center.X - box.ActualWidth / 2) <= 0.5 && Math.Abs(center.Y - box.ActualHeight / 2) <= 0.5,
                "the visible tick is centered within the checkbox for " + option.Content);
        }
        picker.ToggleAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(picker.SelectedPlatforms.Length == 0 && plugin.SelectedLxPlatforms.Count() == 6,
            "clearing checkboxes leaves the saved selection intact before confirmation");
        foreach (var box in picker.Choices.Children.Cast<CheckBox>().Where(b => b.Tag is "kg" or "kw"))
        {
            box.IsChecked = true;
            box.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        var settings = (AppSettings)Get(window, "_settings")!;
        settings.BrowseProvider = registry.FindCatalogue("wy")!.Id;
        registry.SetSelectedLxPlatforms(plugin.Id, picker.SelectedPlatforms);
        Call(window, "RefreshSourceButton");
        anchor.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var choices = menu.Children.OfType<Button>().Select(AutomationProperties.GetName).ToList();
        Check(!choices.Any(text => text.StartsWith("搜索专辑")) && choices.Contains("管理 JS 音源…"),
            "the source menu offers source management without a separate album search action");
        Check(picker.SelectedCount.Text == "已选 2 / 6" && choices.Contains("酷狗") && choices.Contains("酷我") &&
            !choices.Intersect(["网易云","QQ 音乐","汽水（链接）","咪咕"]).Any() &&
            settings.BrowseProvider == registry.FindCatalogue("kg")!.Id,
            "search falls back to an enabled platform and hides every unchecked platform");
        fixture.Control<Popup>("ActionPopup").IsOpen = false;
        var pins = registry.MatchSources(pinResolver: true).Where(s => s.Resolver == plugin.Id).ToArray();
        Check(pins.Select(s => s.Provider.Name).SequenceEqual(["酷狗", "酷我"]),
            "explicit replacement choices pin the selected resolver");
        MatchSource? chosen = null;
        var platforms = (ScrollViewer)typeof(MainWindow).GetMethod("PlatformChoices", InstanceMembers)!
            .Invoke(window, [pins.ToList(), (Action<MatchSource>)(s => chosen = s)])!;
        var grid = ((Panel)platforms.Content).Children.OfType<UniformGrid>().Single();
        var targets = grid.Children.OfType<Button>().ToArray();
        targets[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(targets.Select(t => t.Content).SequenceEqual(["酷狗", "酷我"]) && chosen == pins[1],
            "the shared switch and repair picker invokes only the selected platform and resolver");
        picker.ToggleAll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        registry.SetSelectedLxPlatforms(plugin.Id, picker.SelectedPlatforms);

        var results = dialog.DetailList();
        results.Items.Add(new { Name = "测试", Detail = "歌手", State = "平台" });
        results.IsEnabled = false;
        dialog.SetBody(results);
        LayoutPreview((FrameworkElement)dialog.Content, dialog.Width, 420);
        var bitmap = new RenderTargetBitmap((int)results.ActualWidth, (int)results.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(results);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(50, bitmap.PixelHeight - 20, 1, 1), pixel, 4, 0);
        Check(pixel[3] == 0 && results.Template.FindName("PART_ScrollViewer", results) is ScrollViewer,
            "a disabled repair list keeps its transparent background during validation");
    }

    private static void CheckBatchRepairs(MainWindow window, LocalLibrary library, ScriptRegistry registry,
        AudioProbeStub stub, string directory)
    {
        string script = Path.Combine(directory, "target.js");
        File.WriteAllText(script, """
            module.exports = { id:'chosen',name:'指定曲库',apiVersion:1,
              search(q) { return [
                {id:'right',title:'新歌',artist:'甲',duration:202},
                {id:'other',title:'同名',artist:'乙',duration:200},
                {id:'live',title:'没有这首 (Live)',artist:'某人',duration:200},
                {id:'broken',title:'无法播放',artist:'甲',duration:200}]; },
              getMediaSource(track) { return track.id == 'right' ? 'https://example.org/right.flac' : null; }
            };
            """);
        var add = registry.ImportAsync(script, CancellationToken.None);
        PumpUntil(() => add.IsCompleted);
        registry.SetEnabled(add.GetAwaiter().GetResult(), true);
        var selected = registry.MatchSources(true).Single(s => s.Provider.Id == "chosen");
        List<SharedSong> songs = [
            new("新歌", "甲", "", 200000, Lyrics: new SharedLyrics("[00:00.00]bound", "", 555)),
            new("同名", "甲", "", 200000), new("没有这首", "某人", "", 200000), new("无法播放", "甲", "", 200000)
        ];
        var imported = library.Import([new SharedPlaylist("待修复", songs)], ImportPolicy.New);
        var remaining = imported.Pending.ToList();
        int probes = stub.Requests, processed = 0;
        var task = window.ReplaceMatchesAsync(remaining, selected, (i, _) => processed = i, CancellationToken.None);
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
        var saved = library.Tracks(imported.Ids.Single());
        Check(processed == 4 && stub.Requests == probes + 1 && remaining.Select(t => t.Name)
            .SequenceEqual(["同名", "没有这首", "无法播放"]) && saved.Count == 4 &&
            saved[0] is { ProviderId: "chosen", ItemId: "right", IsUnavailable: false } &&
            library.GetLyric(saved[0]) is { OffsetMs: 555, Bound: 1 },
            "one-click repair only writes verified matches from the selected source, preserving manual lyrics and pending rows");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var stopped = window.ReplaceMatchesAsync(remaining, selected, (_, _) => { }, cancellation.Token);
        Check(stopped.IsCanceled && remaining.Count == 3, "closing a batch cannot advance to another song");

        long mixed = library.Create("整单切换"), other = library.Create("共享同一首");
        var healthy = new TrackItem
        {
            ProviderId = "previous", ItemId = "recording", Id = MediaIdentity.ToQueueId("previous", "recording"),
            Name = "新歌", Artists = "甲", Source = MusicSource.Script, DurationMs = 200000
        };
        var missing = saved[1];
        library.Add(mixed, healthy);
        library.Add(mixed, missing);
        library.Add(other, healthy);
        Call(window, "RefreshLocalPlaylists");
        var tools = new StackPanel();
        Call(window, "AddPlaylistTools", tools, mixed);
        var labels = tools.Children.OfType<Button>().Select(AutomationProperties.GetName).ToArray();
        Check(labels.Contains("一键切换音源…") && labels.Contains("修复失效歌曲（1）…") && labels.Contains("导出歌单…"),
            "playlist actions expose full-list switching separately from the failed subset");
        var sourceOnly = library.Tracks(mixed);
        var switching = window.ReplaceMatchesAsync(sourceOnly, selected, (_, _) => { }, CancellationToken.None);
        PumpUntil(() => switching.IsCompleted);
        Check(switching.GetAwaiter().GetResult() == 0 && sourceOnly.Count == 1 && sourceOnly[0].IsUnavailable &&
              library.Tracks(other).Single().ProviderId == "chosen" &&
              library.Tracks(mixed).Select(t => t.ItemId).SequenceEqual(["right", missing.ItemId]),
            "playlist switching also changes healthy songs in every shared playlist and keeps unmatched rows in place");

        var already = library.Tracks(other);
        probes = stub.Requests;
        var repeat = window.ReplaceMatchesAsync(already, selected, (_, _) => { }, CancellationToken.None);
        Check(repeat.GetAwaiter().GetResult() == 1 && already.Count == 0 && stub.Requests == probes,
            "a healthy song already on the chosen platform is skipped without a network probe");
        var failed = library.Tracks(other);
        library.SetIssue(failed[0], "失效");
        var retry = window.ReplaceMatchesAsync(failed, selected, (_, _) => { }, CancellationToken.None);
        PumpUntil(() => retry.IsCompleted);
        Check(retry.GetAwaiter().GetResult() == 0 && failed.Count == 0 && stub.Requests == probes + 1 &&
              !library.Tracks(other).Single().IsUnavailable,
            "an unavailable item on the target platform is revalidated even when its ID is unchanged");

        var video = new SharedSong("甲《新歌》", "甲", "", 200000,
            new("BV1AbCde1234", 3, 789, "甲《新歌》", "")).ToTrack();
        library.Add(mixed, video);
        library.SetIssue(video, "失效");
        List<TrackItem> Targets(bool failedOnly) => (List<TrackItem>)typeof(MainWindow)
            .GetMethod("PlatformMatchTargets", InstanceMembers)!.Invoke(window, [mixed, failedOnly])!;
        Check(Targets(false).Select(t => t.ItemId).SequenceEqual(["right", missing.ItemId]) &&
              Targets(true).Select(t => t.ItemId).SequenceEqual([missing.ItemId]),
            "both full-list switching and failed-only matching exclude Bilibili from counts and manual review");
        var videoRows = new List<TrackItem> { video };
        probes = stub.Requests;
        var videoSwitch = window.ReplaceMatchesAsync(videoRows, selected, (_, _) => throw new Exception("video entered batch"), CancellationToken.None);
        PumpUntil(() => videoSwitch.IsCompleted);
        Check(videoSwitch.GetAwaiter().GetResult() == 0 && stub.Requests == probes &&
              library.Tracks(mixed).Last() is { Source: MusicSource.Bilibili, BilibiliCid: 789, BilibiliPage: 3, IsUnavailable: true },
            "even a direct batch call never searches, probes or replaces a Bilibili video");

        var scheduling = CheckRepairSchedulingAsync(window, library, directory, stub);
        PumpUntil(() => scheduling.IsCompleted);
        scheduling.GetAwaiter().GetResult();
    }

    private static async Task CheckRepairSchedulingAsync(MainWindow window, LocalLibrary library, string directory, AudioProbeStub http)
    {
        Check(MainWindow.ShouldRefreshSource("链接已过期", true) && MainWindow.ShouldRefreshSource("网络请求失败", false) &&
              !MainWindow.ShouldRefreshSource("HTTP 404", false) && !MainWindow.ShouldRefreshSource("HTTP 429", true),
            "avoid retrying definitive errors and rate limits");
        var requests = new SharedRequests<int, int>();
        var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int starts = 0;
        CancellationToken shared = default;
        Task<int> Start(CancellationToken token) { starts++; shared = token; return result.Task; }
        using var cancel = new CancellationTokenSource();
        var first = requests.RunAsync(1, Start, cancel.Token);
        var second = requests.RunAsync(1, Start, default);
        cancel.Cancel();
        try { await first; throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException) { }
        result.SetResult(42);
        Check(await second == 42 && starts == 1 && !shared.IsCancellationRequested,
            "a cancelled subscriber does not interrupt another subscriber");

        string scripts = Directory.CreateDirectory(Path.Combine(directory, "scheduling")).FullName;
        File.WriteAllText(Path.Combine(scripts, "limit.js"), "// stub");
        var watch = Stopwatch.StartNew();
        int active = 0, peak = 0, searches = 0, links = 0;
        long backoff = 0;
        bool limit = true;
        var registry = new ScriptRegistry(scripts, async (request, token) =>
        {
            if (request.Method != "search")
            {
                links++;
                return JsonSerializer.SerializeToElement("https://example.org/test.flac");
            }
            string name = ((string)((object[])request.Arguments!)[0]).Split(' ')[0];
            if (++searches == 4) backoff = watch.ElapsedMilliseconds;
            peak = Math.Max(peak, ++active);
            try { await Task.Delay(40, token); }
            finally { active--; }
            if (name == "song0" && limit) throw new InvalidOperationException("HTTP 429");
            return JsonSerializer.SerializeToElement(new[] { new { id = name, title = name, artist = "甲", duration = 200 } });
        });
        registry.Plugins.Add(new("limit", "限流", "1", ["search", "getMediaSource"], []));
        Set(window, "_scripts", registry);
        var source = registry.MatchSources(true).Single();
        var songs = Enumerable.Range(0, 5).Select(i => new SharedSong("song"+i, "甲", "", 200000)).ToList();
        var imported = library.Import([new SharedPlaylist("限流", songs)], ImportPolicy.New);
        var remaining = imported.Pending.ToList();
        watch.Restart();
        await window.ReplaceMatchesAsync(remaining, source, (_, _) => { }, default);
        Check(peak == 3 && backoff >= 1400 && watch.ElapsedMilliseconds >= 2900 && searches == 5 &&
              remaining.Count == 1 && remaining[0].Name == "song0", "a throttled batch backs off to one at a time");
        limit = false;
        using var stop = new CancellationTokenSource();
        var stopped = window.ReplaceMatchesAsync(remaining, source, (_, _) => { }, stop.Token);
        stop.Cancel();
        try { await stopped; throw new Exception("batch cancellation ignored"); }
        catch (OperationCanceledException) { }
        Check(remaining.Count == 1 && library.Tracks(imported.Ids.Single())[0].ProviderId == SongIdentity.Pending,
            "cancelling during search cannot commit the batch");
        await window.ReplaceMatchesAsync(remaining, source, (_, _) => { }, default);
        Check(remaining.Count == 0 && library.Tracks(imported.Ids.Single()).All(t => t.ProviderId == "limit"),
            "retrying a throttled song does not reuse a failed search");
        var saved = library.Tracks(imported.Ids.Single())[0];
        int probes = http.Requests, previous = links;
        var probe = typeof(MainWindow).GetMethod("ProbeTrackAsync", InstanceMembers)!;
        Task<bool?> Resolve(bool refresh, bool forPlayback) =>
            (Task<bool?>)probe.Invoke(window, [saved, CancellationToken.None, refresh, null, forPlayback])!;
        Check(await Resolve(true, true) == true && await Resolve(false, true) == true &&
            http.Requests == probes && links == previous + 1, "playback reuses the stream without a separate range request");
        Check(await Resolve(false, false) == true && http.Requests == probes + 1 && links == previous + 1,
            "playlist verification still checks the stream even on a cache hit");
        Console.WriteLine("PASS repair scheduling: shared calls, cancellation, throttling, resume, stream reuse");
    }
}
