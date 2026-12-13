using System.IO;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static partial class Program
{
    private static void CheckLyricPicker(WindowFixture fixture)
    {
        using var matcher = new LyricsMatcher();
        var pending = new TaskCompletionSource<IReadOnlyList<LyricCandidate>>();
        var query = new LyricQuery("同名歌曲", "甲", 183);
        var slow = new LyricSource("slow", "测试源甲", (q, _, _) => q.Title == "同名歌曲" ? pending.Task :
            Task.FromResult<IReadOnlyList<LyricCandidate>>([]));
        var fast = new LyricSource("fast", "测试源乙", (q, _, _) => Task.FromResult<IReadOnlyList<LyricCandidate>>(
            [new(q.Title, "甲", 183, new("[00:02]测试歌词", "[00:02]测试译文"), "test")]));
        var picker = new LyricPicker(matcher, [slow, fast], query, null);
        var dialog = new PlayerDialog("切换歌词源", 674, 516);
        dialog.SetBody(picker);
        var first = picker.SearchAsync();
        PumpUntil(() => picker.Results.Items.Count == 1);
        Check(!first.IsCompleted && picker.Preview.Text.Contains("测试译文") && picker.ApplyButton.IsEnabled,
            "source results and translation preview appear before slower lyric services finish");
        picker.Sources.SelectedIndex = 1;
        Check(picker.Results.Items.Count == 0 && !picker.ApplyButton.IsEnabled && picker.Preview.Text.Length == 0,
            "a pending source cannot apply another source's lyrics");
        picker.Sources.SelectedIndex = 2;
        LyricText? chosen = null;
        picker.Accepted += text => chosen = text;
        picker.ApplyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(chosen is { Source: "测试源乙", Lyric: "[00:02]测试歌词" }, "selected source supplies the actual lyrics for binding");
        picker.Song.Text = "第二首";
        var second = picker.SearchAsync();
        PumpUntil(() => second.IsCompleted);
        second.GetAwaiter().GetResult();
        pending.SetResult([new("旧结果", "乙", 180, new("[00:01]旧歌词"), "test")]);
        PumpUntil(() => first.IsCompleted);
        first.GetAwaiter().GetResult();
        picker.Sources.SelectedIndex = 0;
        Check(picker.Results.Items.Count == 1 && ((LyricPicker.ResultRow)picker.Results.Items[0]).Candidate.Title == "第二首",
            "a late reply cannot replace the current search");
        picker.Sources.SelectedIndex = 1;
        Check(picker.Empty.Visibility == Visibility.Visible && !picker.ApplyButton.IsEnabled,
            "an empty source gives a retry hint and disables binding");
        var window = fixture.Window;
        Set(window, "_lyrics", new List<LyricLine>());
        Call(window, "BindLyricsToVisualTree");
        Check(fixture.Control<StackPanel>("NoLyricsPanel").Visibility == Visibility.Visible &&
              fixture.Control<Button>("ChooseLyricsButton").Visibility == Visibility.Visible, "empty playback view exposes the source switch directly");
        Set(window, "_lyrics", new List<LyricLine> { new() { Text = "测试歌词" } });
        Call(window, "BindLyricsToVisualTree");
        Check(fixture.Control<StackPanel>("NoLyricsPanel").Visibility == Visibility.Collapsed, "matching lyrics hide the empty-state action");
        Console.WriteLine("PASS lyric picker: progressive results, source filter, preview, binding, cancellation and no-lyrics shortcut");
    }

    private static void RenderLyricPicker(string output)
    {
        Directory.CreateDirectory(output);
        using var fixture = new WindowFixture();
        using var matcher = new LyricsMatcher();
        Set(fixture.Window, "_lastCoverPalette", new AmbientPalette());
        Call(fixture.Window, "ApplyPaletteToVisuals", new AmbientPalette());
        var registry = new ScriptRegistry(Path.Combine(Path.GetTempPath(), "DDMusic-LyricPreview-" + Guid.NewGuid()), ScriptHost.ExecuteAsync);
        registry.Plugins.Add(new ScriptPlugin("lx-test", "LX", "1", [], [], Lx: true, LxSources: ["kw","kg","wy","tx","mg","qs"]));
        var query = new LyricQuery("陀飞轮", "陈奕迅", 278);
        var picker = new LyricPicker(matcher, matcher.Sources(registry), query, null);
        var dialog = new PlayerDialog("切换歌词源", 674, 516);
        dialog.SetBody(picker);
        var root = (FrameworkElement)dialog.Content;
        dialog.DialogGlass.Connect(fixture.Window);
        LayoutPreview(root, dialog.Width, dialog.Height);
        AwaitPreview(picker.SearchAsync());
        Check(picker.Results.Items.Count > 1 && picker.Preview.Text.Length > 0, "live lyric candidates and preview");
        Console.WriteLine(string.Join(" / ", picker.Results.Items.Cast<LyricPicker.ResultRow>().Select(r => r.Candidate.Source + " " + r.Duration)));
        RenderPreview(root, output, "lyrics-sources.png", (int)dialog.Width, (int)dialog.Height);
        Call(fixture.Window, "ApplyPaletteToVisuals", new AmbientPalette());
        picker.Sources.SelectedIndex = 2;
        RenderPreview(root, output, "lyrics-source-selected.png", (int)dialog.Width, (int)dialog.Height);
        dialog.DialogGlass.Disconnect();
        picker.Cancel();
    }
}
