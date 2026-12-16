using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

/// <summary>Only typeset the rows in view. The active line has its own reusable ink layer.</summary>
public sealed class DesktopLyricView : FrameworkElement
{
    private sealed record Piece(FormattedText Text, Point Origin, int Start, int Length, bool Translation, bool Rotated = false);
    private sealed record Row(List<Piece> Pieces, double Extent);
    private static readonly DependencyProperty ScrollProperty = DependencyProperty.Register(
        "Scroll", typeof(double), typeof(DesktopLyricView), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    internal double Scroll => (double)GetValue(ScrollProperty);
    private readonly DispatcherTimer _return = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<int, Row> _layout = [];
    private readonly DrawingGroup _sung = new();
    private DrawingBrush? _wordBrush;
    private readonly List<Rect> _textBounds = [];
    private DesktopLine[] _lines = [];
    private DesktopLyricOptions _style = new();
    private static readonly Typeface DefaultTypeface = new(new FontFamily(DesktopLyricOptions.DefaultFont),
        FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private Typeface _font = DefaultTypeface;
    private Brush _normal = Brushes.White, _accent = Brushes.White;
    private bool _vertical, _single, _translate, _playing, _suspended, _fallback;
    private int _active = -1, _position, _word = -1;
    private double _size, _gap;
    private Geometry? _completed;
    private bool _inkComplete;
    private List<Rect> _wordRects = [];
    private bool Timed => !_fallback && _active >= 0 && _style.WordSync && _lines[_active].Words.Length > 0;
    private double Span => _vertical ? ActualWidth : ActualHeight;
    private double Cross => Math.Max(1, (_vertical ? ActualHeight : ActualWidth) - 20);
    internal int ActiveIndex => _active;
    internal bool Browsing => _return.IsEnabled;
    internal bool HasWordTiming => Timed;
    internal bool OnText(Point position) => _textBounds.Any(bounds => bounds.Contains(position));

    public DesktopLyricView()
    {
        ClipToBounds = true;
        _return.Tick += (_, _) =>
        {
            _return.Stop();
            if (_playing) Follow(true, returning: true);
        };
        Unloaded += (_, _) => Suspend(true);
    }

    internal static SolidColorBrush ColorBrush(string? value, string fallback)
    {
        if (value == null || value.Length != 7 || value[0] != '#' || !value.Skip(1).All(Uri.IsHexDigit)) value = fallback;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    internal void Configure(AppSettings settings)
    {
        _style = settings.DesktopLyrics;
        _size = DesktopLyricOptions.FontSize(settings);
        _gap = Math.Clamp(_style.Gap, 0, 60);
        _vertical = settings.DesktopLyricsStyle == "Vertical";
        _single = settings.DesktopLyricsStyle == "Classic";
        _translate = _style.Translation ?? settings.ShowLyricsTranslation;
        _normal = ColorBrush(_style.NormalColor, DesktopLyricOptions.DefaultText);
        _accent = ColorBrush(_style.ActiveColor, DesktopLyricOptions.DefaultHighlight);
        _font = _style.FontFamily == DesktopLyricOptions.DefaultFont
            ? DefaultTypeface
            : new Typeface(new FontFamily($"{_style.FontFamily}, {DesktopLyricOptions.DefaultFont}"),
                FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        Opacity = Math.Clamp(settings.DesktopLyricsOpacity, .06, 1);
        Effect = _style.Shadow && _style.ShadowOpacity > 0 ? new DropShadowEffect
        {
            BlurRadius = 5, ShadowDepth = 1.2, Direction = 270,
            Color = ColorBrush(_style.ShadowColor, DesktopLyricOptions.DefaultShadow).Color,
            Opacity = Math.Clamp(_style.ShadowOpacity, 0, 1)
        } : null;
        ResetLayout();
    }

    internal void SetLines(DesktopLine[] lines, string title, string artist)
    {
        _fallback = lines.Length == 0;
        _lines = _fallback ? [new(title, artist, [], 0)] : lines;
        _active = _fallback ? 0 : -1;
        _position = 0;
        _return.Stop();
        ResetLayout();
    }

    private void ResetLayout()
    {
        _layout.Clear();
        _word = -1;
        _wordRects.Clear();
        _completed = null;
        _wordBrush = null;
        _sung.ClipGeometry = Geometry.Empty;
        _sung.Children.Clear();
        Follow(false);
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ResetLayout();
    }

    internal void Suspend(bool value)
    {
        if (_suspended == value) return;
        _suspended = value;
        if (value)
        {
            _return.Stop();
            BeginAnimation(ScrollProperty, null);
            _sung.ClipGeometry = Geometry.Empty;
            _inkComplete = false;
        }
        else Follow(false);
        InvalidateVisual();
    }

    internal void SetPlaying(bool value)
    {
        if (_playing == value) return;
        _playing = value;
        if (!_suspended && !_return.IsEnabled) Follow(false);
        if (Timed && !_suspended) UpdateInk();
    }

    internal void SetPosition(int index, int milliseconds)
    {
        if (_fallback || _lines.Length == 0) return;
        index = Math.Clamp(index, -1, _lines.Length - 1);
        bool seek = milliseconds < _position - 40 || milliseconds > _position + 450;
        _position = milliseconds;
        if (seek) _return.Stop();
        if (_active != index || seek)
        {
            bool advance = !seek && _playing && _active >= 0 && index == _active + 1;
            if (_active != index) _wordBrush = null;
            _active = index;
            _word = -1;
            _completed = null;
            if (_suspended) return;
            if (!Browsing) Follow(advance);
            InvalidateVisual();
        }
        else if (Timed && !_suspended) UpdateInk();
    }

    private void Follow(bool animate, bool returning = false)
    {
        double target = Math.Max(0, _active);
        double from = Scroll;
        BeginAnimation(ScrollProperty, null);
        SetValue(ScrollProperty, target);
        if (!animate || _single || _suspended || Math.Abs(target - from) > 1.1) return;
        double budget = _active + 1 < _lines.Length ? _lines[_active + 1].StartMs - _position : 1600;
        if (budget <= 120) return;
        bool delayed = _style.DelayScroll && !returning;
        double delay = delayed ? Math.Clamp(budget * .22, 0, 600) : 0;
        double duration = Math.Min(delayed ? 540 : 300, budget - delay - 40);
        if (duration < 60) return;
        // The first animation tick can arrive after the first draw. Keep the
        // base value at the current row so a delayed transition never flashes ahead.
        SetValue(ScrollProperty, from);
        var move = new DoubleAnimationUsingKeyFrames();
        move.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        if (delay > 0) move.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.FromMilliseconds(delay)));
        move.KeyFrames.Add(new EasingDoubleKeyFrame(target, TimeSpan.FromMilliseconds(delay + duration),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        BeginAnimation(ScrollProperty, move);
    }

    internal void Browse(double pixels)
    {
        if (_single || _suspended || _lines.Length < 2) return;
        var target = Math.Clamp(Scroll + pixels / (_size * 1.35 + _gap), 0, _lines.Length - 1);
        BeginAnimation(ScrollProperty, null);
        SetValue(ScrollProperty, target);
        _return.Stop();
        _return.Start();
    }

    internal void ResumeFollow()
    {
        _return.Stop();
        Follow(false);
    }

    private Row MeasureRow(int index)
    {
        if (_layout.TryGetValue(index, out var cached)) return cached;
        var line = _lines[index];
        var parts = new List<Piece>();
        double extent = 0;
        double zoom = _style.Zoom ? 1.08 : 1;
        double width = Math.Max(1, Cross / zoom);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        FormattedText Format(string value, double size) => new(value, CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, _font, size, _normal, pixelsPerDip);
        void Add(string value, bool secondary)
        {
            double size = secondary ? _size * .75 : _size;
            if (!_vertical)
            {
                var run = Format(value, size);
                if (_single)
                {
                    double availableHeight = Math.Max(1, (Span - _gap) / zoom);
                    double heightLimit = ((_translate || _fallback) && line.Translation.Length > 0)
                        ? (availableHeight - _gap / 4) * (secondary ? .42 : .58) : availableHeight;
                    double fit = Math.Min(width / Math.Max(1, run.Width), heightLimit / run.Height);
                    if (fit < 1) run = Format(value, Math.Max(10, size * fit * .98));
                    run.MaxLineCount = 1;
                    run.Trimming = TextTrimming.CharacterEllipsis;
                }
                run.MaxTextWidth = width;
                run.TextAlignment = _style.Align switch { "Start" => TextAlignment.Left, "End" => TextAlignment.Right, _ => TextAlignment.Center };
                parts.Add(new(run, new Point((Cross - width) / 2, extent), 0, value.Length, secondary));
                extent += run.Height;
                return;
            }

            // A Latin line reads as continuous rotated text, rather than a column of letters.
            if (value.All(c => c < 0x2E80) && value.Any(char.IsLetter))
            {
                var run = Format(value, size);
                run.MaxTextWidth = width;
                run.TextAlignment = _style.Align switch { "Start" => TextAlignment.Left, "End" => TextAlignment.Right, _ => TextAlignment.Center };
                parts.Add(new(run, new Point((Cross - width) / 2, extent), 0, value.Length, secondary, true));
                extent += run.Height;
                return;
            }

            // Keep each CJK glyph upright. A text element may contain surrogate pairs
            // and combining marks; never split it at a UTF-16 code unit boundary.
            var offsets = StringInfo.ParseCombiningCharacters(value);
            double step = size * 1.24;
            int perColumn = Math.Max(1, (int)(width / step));
            for (int i = 0; i < offsets.Length; i += perColumn)
            {
                int count = Math.Min(perColumn, offsets.Length - i);
                double free = Math.Max(0, width - count * step);
                double y = (Cross - width) / 2 + (_style.Align switch { "Start" => 0, "End" => free, _ => free / 2 });
                extent += step;
                for (int j = i; j < i + count; j++)
                {
                    int end = j + 1 < offsets.Length ? offsets[j + 1] : value.Length;
                    var glyph = Format(value[offsets[j]..end], size);
                    parts.Add(new(glyph, new Point(-extent + (step - glyph.Width) / 2, y + (step - glyph.Height) / 2),
                        offsets[j], end - offsets[j], secondary));
                    y += step;
                }
            }
        }
        Add(line.Text, false);
        if ((_translate || _fallback) && !string.IsNullOrWhiteSpace(line.Translation))
        {
            extent += _gap / 4;
            Add(line.Translation, true);
        }
        return _layout[index] = new(parts, Math.Max(1, extent));
    }

    private double Space(Row row) => row.Extent * (_style.Zoom ? 1.08 : 1) + _gap;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        _textBounds.Clear();
        if (_suspended || _lines.Length == 0 || Span < 1 || Cross <= 1) return;
        int anchor = Math.Clamp((int)Scroll, 0, _lines.Length - 1);
        var row = MeasureRow(anchor);
        bool edge = _style.AnchorStart && !_single && !_fallback;
        double stride = !edge && anchor + 1 < _lines.Length && Scroll != anchor
            ? (Space(row) + Space(MeasureRow(anchor + 1))) / 2 : Space(row);
        double origin = (edge ? 6 : (Span - Space(row)) / 2) - (Scroll - anchor) * stride;
        DrawRow(dc, row, anchor, origin);
        if (_single || _fallback) return;
        double pos = origin;
        for (int i = anchor - 1; i >= 0 && pos > 0; i--)
        {
            var prev = MeasureRow(i);
            pos -= Space(prev);
            DrawRow(dc, prev, i, pos);
        }
        pos = origin + Space(row);
        for (int i = anchor + 1; i < _lines.Length && pos < Span; i++)
        {
            var next = MeasureRow(i);
            DrawRow(dc, next, i, pos);
            pos += Space(next);
        }
        if (_layout.Count > 100)
            foreach (var key in _layout.Keys.Where(i => Math.Abs(i - anchor) > 40).ToArray()) _layout.Remove(key);
    }

    private void DrawRow(DrawingContext dc, Row row, int index, double origin)
    {
        bool active = index == _active || (_single && _active < 0);
        double start = origin + (Space(row) - row.Extent) / 2;
        var originPoint = new Point(_vertical ? ActualWidth - start : 10, _vertical ? 10 : start);
        dc.PushTransform(new TranslateTransform(originPoint.X, originPoint.Y));
        bool zoom = _style.Zoom && active;
        if (zoom) dc.PushTransform(new ScaleTransform(1.08, 1.08, _vertical ? -row.Extent / 2 : Cross / 2,
            _vertical ? Cross / 2 : row.Extent / 2));
        if (!active) dc.PushOpacity(.78);
        bool timed = active && Timed;
        if (timed)
        {
            _wordBrush ??= CreateWordBrush(row);
            UpdateInk();
        }
        foreach (var part in row.Pieces)
        {
            if (part.Translation) dc.PushOpacity(.82);
            Brush brush = timed && !part.Translation ? _wordBrush! : index <= _active ? _accent : _normal;
            part.Text.SetForegroundBrush(brush);
            DrawPiece(dc, part);
            var left = part.Text.TextAlignment switch
            {
                TextAlignment.Center => (part.Text.MaxTextWidth - part.Text.Width) / 2,
                TextAlignment.Right => part.Text.MaxTextWidth - part.Text.Width,
                _ => 0
            };
            var box = new Rect(part.Origin.X + left, part.Origin.Y, part.Text.Width, part.Text.Height);
            if (part.Rotated) box = new Rect(-box.Bottom, box.Left, box.Height, box.Width);
            box.Offset(originPoint.X, originPoint.Y);
            _textBounds.Add(box);
            if (part.Translation) dc.Pop();
        }
        if (!active) dc.Pop();
        if (zoom) dc.Pop();
        dc.Pop();
    }

    // Animate the two colors inside a single foreground brush. Drawing a second
    // copy of the text would darken or thicken antialiased edges as each word fills.
    private DrawingBrush CreateWordBrush(Row row)
    {
        var bounds = _vertical ? new Rect(-row.Extent, 0, row.Extent, Cross) : new Rect(0, 0, Cross, row.Extent);
        bounds.Inflate(4, 4);
        using (var ink = _sung.Open()) ink.DrawRectangle(_accent, null, bounds);
        var colors = new DrawingGroup();
        using (var dc = colors.Open())
        {
            dc.DrawRectangle(_normal, null, bounds);
            dc.DrawDrawing(_sung);
        }
        return new DrawingBrush(colors)
        {
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = bounds,
            Transform = row.Pieces[0].Rotated ? new RotateTransform(-90) : Transform.Identity
        };
    }

    private static void DrawPiece(DrawingContext dc, Piece piece)
    {
        if (piece.Rotated) dc.PushTransform(new RotateTransform(90));
        dc.DrawText(piece.Text, piece.Origin);
        if (piece.Rotated) dc.Pop();
    }

    private IEnumerable<Rect> Highlight(int start, int length)
    {
        foreach (var piece in MeasureRow(_active).Pieces)
        {
            if (piece.Translation) continue;
            int a = Math.Max(start, piece.Start);
            int b = Math.Min(start + length, piece.Start + piece.Length);
            if (b <= a) continue;
            var region = piece.Text.BuildHighlightGeometry(piece.Origin, a - piece.Start, b - a);
            if (region == null) continue;
            foreach (var figure in region.GetFlattenedPathGeometry().Figures)
            {
                var rect = new PathGeometry([figure]).Bounds;
                if (!rect.IsEmpty) yield return piece.Rotated ? new Rect(-rect.Bottom, rect.Left, rect.Height, rect.Width) : rect;
            }
        }
    }

    // Update only the foreground clip, never rebuild the list on the playback tick.
    private void UpdateInk()
    {
        var line = _lines[_active];
        int elapsed = _position - line.StartMs;
        int index = _word;
        if (index >= 0 && elapsed < line.Words[index].Start) index = -1;
        while (index + 1 < line.Words.Length && elapsed >= line.Words[index + 1].Start) index++;
        if (index < 0) { _word = -1; _sung.ClipGeometry = Geometry.Empty; return; }
        var word = line.Words[index];
        if (index == _word && _inkComplete && elapsed >= word.Start + word.Duration) return;
        _inkComplete = elapsed >= word.Start + word.Duration;
        if (index != _word)
        {
            _word = index;
            var done = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var rect in Highlight(0, word.Index)) done.Children.Add(new RectangleGeometry(rect));
            done.Freeze();
            _completed = done;
            _wordRects = Highlight(word.Index, word.Length).ToList();
        }
        double progress = word.Duration == 0 ? 1 : Math.Clamp((double)(elapsed - word.Start) / word.Duration, 0, 1);
        var clip = new GeometryGroup { FillRule = FillRule.Nonzero };
        if (_completed != null) clip.Children.Add(_completed);
        double length = _wordRects.Sum(r => _vertical ? r.Height : r.Width);
        double current = progress * length;
        foreach (var rect in _wordRects)
        {
            double size = _vertical ? rect.Height : rect.Width;
            if (size <= 0) continue;
            double used = Math.Clamp(current, 0, size);
            var partial = new RectangleGeometry(new Rect(rect.X, rect.Y, _vertical ? rect.Width : used, _vertical ? used : rect.Height));
            if (_playing && current >= 0 && used < size && length > 0)
                partial.BeginAnimation(RectangleGeometry.RectProperty, new RectAnimation(rect,
                    TimeSpan.FromMilliseconds(word.Duration * (size - used) / length)));
            clip.Children.Add(partial);
            current -= size;
        }
        _sung.ClipGeometry = clip;
    }
}
