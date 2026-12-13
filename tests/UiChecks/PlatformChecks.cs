using System.IO;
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
        Check(picker.SelectedCount.Text == "已选 2 / 6" && choices.Contains("酷狗") && choices.Contains("酷我") &&
            !choices.Intersect(["网易云","QQ 音乐","汽水（链接）","咪咕"]).Any() &&
            settings.BrowseProvider == registry.FindCatalogue("kg")!.Id,
            "search falls back to an enabled platform and hides every unchecked platform");
        fixture.Control<Popup>("ActionPopup").IsOpen = false;
        var pins = registry.MatchSources(pinResolver: true).Where(s => s.Resolver == plugin.Id).ToArray();
        Check(pins.Select(s => s.Provider.Name).SequenceEqual(["酷狗", "酷我"]),
            "explicit replacement choices pin the selected resolver");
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
        var selected = registry.MatchSources(true).Single(s => s.Provider.Id == add.GetAwaiter().GetResult().Id);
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
    }
}
