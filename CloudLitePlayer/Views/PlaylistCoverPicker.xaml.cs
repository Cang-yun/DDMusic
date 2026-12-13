using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Views;

internal partial class PlaylistCoverPicker : UserControl
{
    private const int PageSize = 8;
    private readonly List<TrackItem> _tracks;
    private List<TrackItem> _matches = [];
    private int _page;
    private string _selected;
    public event Action<TrackItem?>? Accepted;
    public int Columns { get; }
    public int Rows { get; }

    public PlaylistCoverPicker(IEnumerable<TrackItem> tracks, string current)
    {
        _tracks = tracks.Where(t => !string.IsNullOrWhiteSpace(t.CoverUrl)).ToList();
        _selected = current;
        int count = _tracks.Select(t => t.CoverUrl).Distinct().Take(5).Count();
        Columns = Math.Clamp(count, 1, 4);
        Rows = count > 4 ? 2 : 1;
        InitializeComponent();
        Filter("", revealCurrent: true);
    }

    public PlayerDialog CreateDialog()
    {
        var dialog = new PlayerDialog("更换歌单封面", Math.Max(410, 58 + 133 * Columns), 210 + 156 * Rows);
        dialog.SetBody(this);
        return dialog;
    }

    private void Query_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Filter(Query.Text.Trim(), revealCurrent: false);
    }

    private void Filter(string query, bool revealCurrent)
    {
        // Search before grouping so another track from the same album can still find its cover.
        _matches = _tracks.Where(t => t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            t.Artists.Contains(query, StringComparison.OrdinalIgnoreCase) || t.Album.Contains(query, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(t => t.CoverUrl).ToList();
        int selected = revealCurrent ? _matches.FindIndex(t => t.CoverUrl == _selected) : 0;
        ShowPage(Math.Max(0, selected) / PageSize);
    }

    private void ShowPage(int page)
    {
        _page = page;
        var items = _matches.Skip(page * PageSize).Take(PageSize).ToArray();
        Covers.ItemsSource = items;
        Covers.SelectedItem = items.FirstOrDefault(t => t.CoverUrl == _selected);
        Confirm.IsEnabled = Covers.SelectedItem != null;
        int count = (_matches.Count + PageSize - 1) / PageSize;
        Pager.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageNumber.Text = $"{page + 1} / {count}";
        Previous.IsEnabled = page > 0;
        Next.IsEnabled = page + 1 < count;
        Empty.Text = _tracks.Count == 0 ? "歌单里还没有带封面的歌曲" : "没有找到匹配的封面";
        Empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Previous_Click(object sender, RoutedEventArgs e) => ShowPage(_page - 1);
    private void Next_Click(object sender, RoutedEventArgs e) => ShowPage(_page + 1);
    private void Covers_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Confirm.IsEnabled = Covers.SelectedItem is TrackItem;
        if (Covers.SelectedItem is TrackItem track) _selected = track.CoverUrl;
    }
    private void Covers_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(Covers, origin) is ListBoxItem { DataContext: TrackItem track })
            Accepted?.Invoke(track);
    }
    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (Covers.SelectedItem is TrackItem track) Accepted?.Invoke(track);
    }
    private void Reset_Click(object sender, RoutedEventArgs e) => Accepted?.Invoke(null);
}
