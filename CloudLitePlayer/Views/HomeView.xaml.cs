using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

public partial class HomeView : UserControl
{
    internal event Action<TrackItem, IReadOnlyList<TrackItem>, string>? PlayRequested;
    internal event Action<IMusicProvider, MusicChart>? ChartRequested;

    private IMusicProvider? _source;
    private ImageCacheService? _images;
    private string _sourceRevision = "";
    private IReadOnlyList<MusicChart> _charts = [];
    private string? _selectedChartId;
    private readonly Dictionary<string, string> _selectedCharts = [];
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private List<TrackItem> _discovered = [];
    private CancellationTokenSource? _requestCts;
    private CancellationTokenSource? _artworkCts;
    private long _requestRevision;
    private string? _loadedKey;
    private bool _isLoading;
    private readonly Dictionary<string, (DateTimeOffset Until, List<TrackItem> Tracks)> _cache = [];

    public HomeView()
    {
        InitializeComponent();
        Loaded += (_, _) => { ResizeCards(); if (IsVisible) { _refreshTimer.Start(); _ = LoadDiscoveryAsync(); } };
        Unloaded += (_, _) => { _refreshTimer.Stop(); CancelDiscovery(); };
        _refreshTimer.Tick += async (_, _) => { if (IsVisible && IsLoaded) await LoadDiscoveryAsync(); };
    }

    internal void Configure(IMusicProvider source, string revision, ImageCacheService? images)
    {
        bool changed = _source?.Id != source.Id || _sourceRevision != revision;
        _source = source;
        _sourceRevision = revision;
        _images = images;
        if (changed)
        {
            CancelDiscovery();
            _discovered = [];
            _loadedKey = null;
            _charts = [];
            _selectedChartId = _selectedCharts.GetValueOrDefault(source.Id);
            TopicPanel.Children.Clear();
            DiscoveryItems.ItemsSource = null;
        }
        UpdateTopicButtons();
        ResizeCards();
        if (IsVisible && IsLoaded) _ = LoadDiscoveryAsync();
    }

    internal MusicChart? CurrentChart => _charts.FirstOrDefault(chart => chart.Id == _selectedChartId);
    private string CacheKey => _source!.Id + "\0" + _sourceRevision + "\0" + _selectedChartId;

    internal async Task LoadDiscoveryAsync(bool force = false)
    {
        if (_source == null) return;
        if (!_source.CanDiscover)
        {
            CancelDiscovery();
            _discovered = [];
            DiscoveryItems.ItemsSource = null;
            TopicPanel.Visibility = MoreButton.Visibility = Visibility.Collapsed;
            ShowMessage("这个音源暂未提供排行榜", _source is ScriptMusicProvider { CataloguePlatform: "qs" }
                ? "可在侧栏搜索框粘贴汽水歌曲链接" : "可以使用侧栏搜索音乐，或切换其他音源浏览榜单", retry: false);
            return;
        }
        if (!force && _isLoading) return;
        if (!force && CurrentChart != null && _loadedKey == CacheKey && _discovered.Count > 0 &&
            _cache.TryGetValue(CacheKey, out var existing) && existing.Until > Clock.GetUtcNow())
        {
            // Re-entering the page resumes covers cancelled when it was hidden.
            if (_artworkCts == null) ResizeCards(refresh: true);
            return;
        }

        CancelDiscovery();
        var source = _source;
        var cts = _requestCts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        long revision = ++_requestRevision;
        _isLoading = true;
        _discovered = [];
        DiscoveryItems.ItemsSource = null;
        MoreButton.IsEnabled = false;
        MoreButton.Visibility = Visibility.Collapsed;
        ShowMessage("正在加载排行榜", source.Name, retry: false);
        try
        {
            if (_charts.Count == 0)
            {
                var charts = await source.GetChartsAsync(cts.Token).WaitAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (revision != _requestRevision) return;
                _charts = charts;
                if (CurrentChart == null) _selectedChartId = charts.FirstOrDefault()?.Id;
                BuildChartButtons();
            }
            if (CurrentChart == null)
            {
                ShowMessage("这个音源暂未提供排行榜", "可以使用侧栏搜索音乐，或切换其他音源浏览榜单", retry: false);
                return;
            }
            _selectedCharts[source.Id] = CurrentChart.Id;
            string key = CacheKey;
            _loadedKey = key;
            if (!force && _cache.TryGetValue(key, out var cached) && cached.Until > Clock.GetUtcNow())
                _discovered = cached.Tracks;
            else
            {
                var result = await source.LoadChartAsync(CurrentChart.Id, 1, cts.Token).WaitAsync(cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (revision != _requestRevision) return;
                _discovered = result.Tracks.Where(t => !string.IsNullOrWhiteSpace(t.Name))
                    .DistinctBy(t => (t.ProviderId, t.ItemId)).Take(60).ToList();
                if (_cache.Count >= 12) _cache.Clear();
                if (_discovered.Count > 0) _cache[key] = (Clock.GetUtcNow().AddMinutes(10), _discovered);
            }
            if (_discovered.Count == 0)
                ShowMessage("这个榜单暂时没有曲目", "可以重新加载，或查看其他榜单", retry: true);
            else
            {
                DiscoveryMessagePanel.Visibility = Visibility.Collapsed;
                MoreButton.Visibility = Visibility.Visible;
                ResizeCards(refresh: true);
            }
        }
        catch (OperationCanceledException) when (revision != _requestRevision) { }
        catch (Exception error)
        {
            if (revision != _requestRevision) return;
            ShowMessage("榜单暂时没加载出来", error is OperationCanceledException
                ? "请求超时，可以重新加载或切换音源" : "可以重新加载或切换音源", retry: true);
        }
        finally
        {
            if (revision == _requestRevision)
            {
                _isLoading = false;
                MoreButton.IsEnabled = true;
                _requestCts = null;
            }
            cts.Dispose();
        }
    }

    private void BuildChartButtons()
    {
        TopicPanel.Children.Clear();
        TopicPanel.Visibility = _charts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var chart in _charts)
        {
            var button = new Button { Content = chart.Name, Tag = chart.Id, Margin = new Thickness(4, 0, 4, 4) };
            // Reserve room for at least one recommendation row even with 20 long plugin chart names.
            if (_charts.Count > 5)
            {
                int tabsPerLine = (_charts.Count + 4) / 5;
                button.MaxWidth = 480 / tabsPerLine - button.Margin.Left - button.Margin.Right;
                button.ToolTip = chart.Name;
            }
            button.Click += Topic_Click;
            TopicPanel.Children.Add(button);
        }
        UpdateTopicButtons();
    }

    private void ShowMessage(string title, string detail, bool retry)
    {
        DiscoveryMessagePanel.Visibility = Visibility.Visible;
        DiscoveryMessage.Text = title;
        DiscoveryDetail.Text = detail;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelDiscovery()
    {
        ++_requestRevision;
        _requestCts?.Cancel();
        _requestCts = null;
        _isLoading = false;
        _artworkCts?.Cancel();
        _artworkCts?.Dispose();
        _artworkCts = null;
    }

    private void RenderBatch(int count, CardLayout layout)
    {
        _artworkCts?.Cancel();
        _artworkCts?.Dispose();
        var cts = _artworkCts = new CancellationTokenSource();
        var items = _discovered.Take(count).Select((t, i) => new HomeTrack(t) { Layout = layout, Rank = (i + 1).ToString("00") }).ToArray();
        DiscoveryItems.ItemsSource = items;
        foreach (var item in items) _ = LoadArtworkAsync(item, cts.Token);
    }

    private async Task LoadArtworkAsync(HomeTrack item, CancellationToken ct)
    {
        if (_images == null) return;
        try
        {
            var image = await _images.GetPlaybackArtworkAsync(item.Track, ct);
            if (!ct.IsCancellationRequested) item.Artwork = image;
        }
        catch (OperationCanceledException) { }
        catch { /* Keep the music glyph when artwork is unavailable. */ }
    }

    private void ResizeCards(bool refresh = false)
    {
        bool wide = _source?.Id == MediaIdentity.Bilibili;
        double width = DiscoveryStage.ActualWidth;
        int columns = width >= (wide ? 1080 : 720) ? 4 : 3;
        if (FindPanel<UniformGrid>(DiscoveryItems) is { } panel) panel.Columns = columns;
        if (_discovered.Count == 0) return;

        // The star row already excludes the player, title and wrapped chart tabs.
        double height = DiscoveryStage.ActualHeight;
        // A cached chart can arrive before the first layout pass.
        if (width <= 0 || height <= 0)
        {
            if (!refresh) return;
            width = 596;
            height = 340;
        }
        int rows = _discovered.Count > columns && height >= 2 * CardLayout.MinimumRowHeight(wide) ? 2 : 1;
        int count = Math.Min(_discovered.Count, rows * columns);
        var layout = CardLayout.Fit(width, height, columns, rows, wide);
        if (refresh || DiscoveryItems.ItemsSource is not HomeTrack[] items || items.Length != count)
            RenderBatch(count, layout);
        else
            foreach (var item in items) item.Layout = layout;
    }

    internal readonly record struct CardLayout(double Width, double Height, Thickness Padding,
        Thickness RowGap, Thickness TitleGap, Thickness ArtistGap)
    {
        // Two title lines, one author line, compact padding/border, text gaps and DPI rounding.
        private const int CompactOverhead = 2 * 22 + 20 + 2 * (4 + 1) + 6 + 3 + 4;
        public static int MinimumRowHeight(bool wide) => CompactOverhead + (wide ? 96 : 132);

        public static CardLayout Fit(double width, double height, int columns, int rows, bool wide)
        {
            double aspect = wide ? 16d / 9 : 1;
            // The items control extends 8px on either side. Each card has 8px padding and a 1px border.
            double cellWidth = Math.Floor((width + 16) / columns);
            double naturalHeight = Math.Min(280, Math.Max(1, cellWidth - 18)) / aspect;
            double available = Math.Floor(height / rows) - CompactOverhead;
            double cover = Math.Min(naturalHeight, Math.Max(1, available));
            // Restore the original spacing as room becomes available, without stretching the image.
            double space = Math.Clamp((available - naturalHeight) / 33, 0, 1);
            double pad = 4 + Math.Floor(4 * space);
            return new(cover * aspect, cover, new Thickness(8, pad, 8, pad),
                new Thickness(0, 0, 0, Math.Floor(16 * space)),
                new Thickness(0, 6 + Math.Floor(6 * space), 0, 0),
                new Thickness(0, 3 + Math.Floor(3 * space), 0, 0));
        }
    }

    private static T? FindPanel<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindPanel<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private void DiscoveryStage_SizeChanged(object sender, SizeChangedEventArgs e) => ResizeCards();
    private void Home_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) { ResizeCards(); if (IsLoaded) { _refreshTimer.Start(); _ = LoadDiscoveryAsync(); } }
        else { _refreshTimer.Stop(); CancelDiscovery(); if (_discovered.Count == 0) _loadedKey = null; }
    }

    private void Artwork_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Border border) border.Clip = new RectangleGeometry(new Rect(e.NewSize), border.CornerRadius.TopLeft, border.CornerRadius.TopLeft);
    }

    private async void Topic_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string topic } || topic == _selectedChartId) return;
        CancelDiscovery();
        _selectedChartId = topic;
        UpdateTopicButtons();
        await LoadDiscoveryAsync();
    }

    private void UpdateTopicButtons()
    {
        foreach (var button in TopicPanel.Children.OfType<Button>())
        {
            bool selected = Equals(button.Tag, _selectedChartId);
            button.Style = (Style)Resources[selected ? "SelectedChartTab" : "ChartTab"];
        }
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await LoadDiscoveryAsync(force: true);
    private void Discovery_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: TrackItem track }) PlayRequested?.Invoke(track, _discovered.ToArray(), CurrentChart?.Name ?? "排行榜");
    }
    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (_source != null && CurrentChart is { } chart) ChartRequested?.Invoke(_source, chart);
    }

    internal sealed class HomeTrack(TrackItem track) : INotifyPropertyChanged
    {
        public TrackItem Track { get; } = track;
        public string Rank { get; init; } = "";
        private ImageSource? _artwork;
        public ImageSource? Artwork { get => _artwork; set { _artwork = value; Changed(); } }
        private CardLayout _layout;
        public CardLayout Layout
        {
            get => _layout;
            set { if (_layout != value) { _layout = value; Changed(); } }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
