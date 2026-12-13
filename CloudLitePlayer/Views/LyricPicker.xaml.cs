using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

internal partial class LyricPicker : UserControl
{
    private readonly LyricsMatcher _matcher;
    private readonly IReadOnlyList<LyricSource> _sources;
    private readonly Dictionary<string, IReadOnlyList<LyricCandidate>> _results = [];
    private LyricQuery _query;
    private CancellationTokenSource? _search;
    private readonly string _current;
    private bool _updatingResults;
    private ResultRow? _previewRow;
    internal event Action<LyricText>? Accepted;

    internal LyricPicker(LyricsMatcher matcher, IReadOnlyList<LyricSource> sources, LyricQuery query, string? current)
    {
        InitializeComponent();
        _matcher = matcher;
        _sources = sources;
        _query = query;
        _current = string.IsNullOrEmpty(current) ? "" : $"当前歌词 · {current}";
        Song.Text = query.Title;
        Singer.Text = query.Artist;
        Sources.ItemsSource = sources.Select(s => new SourceTab(s.Id, s.Name)).Prepend(new("", "全部")).ToList();
        Sources.SelectedIndex = 0;
        Song.TextChanged += (_, _) => SearchButton.IsEnabled = !string.IsNullOrWhiteSpace(Song.Text);
        Loaded += async (_, _) => { Song.Focus(); await SearchAsync(); };
        Unloaded += (_, _) => Cancel();
    }

    internal void Cancel()
    {
        _search?.Cancel();
        _search = null;
    }

    internal async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(Song.Text)) return;
        Cancel();
        using var cts = _search = new CancellationTokenSource();
        _results.Clear();
        _query = _query with { Title = Song.Text.Trim(), Artist = Singer.Text.Trim() };
        Refresh();
        try
        {
            await _matcher.SearchAsync(_query, _sources, cts.Token, completed: (source, rows) =>
            {
                if (_search != cts) return;
                _results[source.Id] = rows;
                Refresh();
            });
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            if (_search == cts) { _search = null; Refresh(); }
        }
    }

    private void Refresh()
    {
        if (Sources.SelectedItem is not SourceTab tab) return;
        var previous = Results.SelectedItem as ResultRow;
        var rows = _results.Where(group => tab.Id.Length == 0 || tab.Id == group.Key)
            .SelectMany(group => group.Value).OrderByDescending(row => LyricsMatcher.Relevance(_query, row))
            .ThenBy(row => LyricsMatcher.Distance(_query, row)).Select(row => new ResultRow(row)).ToArray();
        if (!Results.Items.Cast<ResultRow>().SequenceEqual(rows))
        {
            _updatingResults = true;
            Results.ItemsSource = rows;
            Results.SelectedItem = rows.FirstOrDefault(row => row == previous) ?? rows.FirstOrDefault();
            _updatingResults = false;
            UpdatePreview();
        }
        bool pending = _search != null && (tab.Id.Length == 0 ? _results.Count < _sources.Count : !_results.ContainsKey(tab.Id));
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = pending ? "正在查找同步歌词…" : "没有找到同步歌词\n试试修改歌名或清空歌手";
        Status.Text = pending ? $"正在查找 · 已找到 {rows.Length} 份歌词" :
            _current.Length > 0 ? _current : $"找到 {rows.Length} 份同步歌词";
    }

    private void Result_Changed(object sender, SelectionChangedEventArgs e) => UpdatePreview();

    private void UpdatePreview()
    {
        var row = Results.SelectedItem as ResultRow;
        if (_updatingResults || _previewRow == row) return;
        _previewRow = row;
        ApplyButton.IsEnabled = row != null;
        PreviewTitle.Text = row == null ? "歌词预览" : $"{row.Candidate.Source} · 歌词预览";
        var text = row?.Candidate.Text;
        var lines = LrcParser.Parse(text?.Lyric, text?.Translation);
        Preview.Text = string.Join("\n", lines.Select(line => line.HasTranslation
            ? line.Text + "\n" + line.Translation : line.Text));
        PreviewScroll.ScrollToTop();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();
    private async void SearchFields_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await SearchAsync();
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs e) => Refresh();

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is ResultRow row) Accepted?.Invoke(row.Candidate.Text);
    }

    private void Result_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: ResultRow row })
        {
            e.Handled = true;
            Accepted?.Invoke(row.Candidate.Text);
        }
    }

    internal sealed record SourceTab(string Id, string Name);
    internal sealed record ResultRow(LyricCandidate Candidate)
    {
        public string Subtitle => string.IsNullOrWhiteSpace(Candidate.Artist)
            ? Candidate.Source : $"{Candidate.Source} · {Candidate.Artist}";
        public string Duration => Candidate.DurationSeconds is > 0 and <= 86400
            ? $"{(int)Candidate.DurationSeconds / 60:00}:{(int)Candidate.DurationSeconds % 60:00}" : "";
    }
}
