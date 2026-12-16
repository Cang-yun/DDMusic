using System.Text;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Offsets refer to UTF-16 positions in the displayed line. Times are relative to its
// original start, so a manually calibrated lyric moves as one unit.
internal readonly record struct DesktopWord(int Index, int Length, int Start, int Duration);

internal sealed record DesktopLine(string Text, string Translation, DesktopWord[] Words, int StartMs);

internal static partial class DesktopWordTiming
{
    [GeneratedRegex(@"\[kuwo:([0-7]{1,7})\]", RegexOptions.IgnoreCase)]
    private static partial Regex KuwoHeader();
    [GeneratedRegex(@"<(-?[0-9]{1,9}),(-?[0-9]{1,9})(?:,-?[0-9]{1,9})?>")]
    private static partial Regex TimingTag();
    [GeneratedRegex(@"<([0-9]{1,2}):([0-9]{2})[.:]([0-9]{1,3})>")]
    private static partial Regex EnhancedTag();

    internal static (int Start, int Length) KuwoScale(string text)
    {
        var match = KuwoHeader().Match(text);
        if (!match.Success) return default;
        int code = Convert.ToInt32(match.Groups[1].Value, 8);
        return (code / 10, code % 10);
    }

    internal static string NormalizeKuwo(string text, (int Start, int Length) scale)
    {
        if (scale.Start == 0 || scale.Length == 0) return text;
        return TimingTag().Replace(text, m =>
        {
            int a = int.Parse(m.Groups[1].ValueSpan), b = int.Parse(m.Groups[2].ValueSpan);
            return $"<{Math.Abs(a + b) / (scale.Start * 2)},{Math.Abs(a - b) / (scale.Length * 2)}>";
        });
    }

    // Use the same validation as the renderer. A label, an empty track or a
    // single duration spanning a whole sentence isn't a word-synced recording.
    internal static bool HasUsableWords(LyricText lyric)
    {
        if (string.IsNullOrEmpty(lyric.WordLyric) && !lyric.Lyric.Contains('<')) return false;
        var lines = Build(LrcParser.Parse(lyric.Lyric), lyric.WordLyric, 0);
        return lines.Any(line => line.Words.Length > 1 &&
            line.Words[^1].Start > line.Words[0].Start && line.Words.Any(word => word.Duration > 0));
    }

    internal static DesktopLine[] Build(IReadOnlyList<LyricLine> lines, string? wordLyric, int offset)
    {
        // Never apply another version's timings to a different lyric or translation.
        var timed = new Dictionary<(int, string), DesktopLine>();
        if (wordLyric is { Length: > 0 and <= 512000 })
        {
            foreach (var row in LrcParser.Parse(wordLyric))
            {
                int time = (int)row.Time.TotalMilliseconds + offset;
                var parsed = Parse(row.Text, time, offset);
                if (parsed.Words.Length != 0) timed.TryAdd((Math.Max(0, time), parsed.Text), parsed);
            }
        }

        var result = new DesktopLine[lines.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var row = lines[i];
            int time = (int)row.Time.TotalMilliseconds;
            var plain = Parse(row.Text, time, offset);
            var parsed = timed.GetValueOrDefault((time, plain.Text), plain);
            result[i] = parsed with { Translation = row.Translation };
        }
        return result;
    }

    private static DesktopLine Parse(string raw, int time, int offset)
    {
        if (!raw.Contains('<')) return new(raw, "", [], time);
        bool enhanced = EnhancedTag().IsMatch(raw);
        var matches = (enhanced ? EnhancedTag() : TimingTag()).Matches(raw);
        if (matches.Count == 0) return new(raw, "", [], time);
        var text = new StringBuilder(raw[..matches[0].Index]);
        List<DesktopWord> words = [];
        bool valid = true;
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            int start = int.Parse(m.Groups[1].ValueSpan);
            int duration = int.Parse(m.Groups[2].ValueSpan);
            if (enhanced)
            {
                start = (start * 60 + duration) * 1000 + int.Parse(m.Groups[3].Value.PadRight(3, '0')) - time + offset;
                duration = 0; // An end tag, when supplied, finishes the final syllable.
            }
            if (start < 0 || duration < 0 || start > 3600000 || duration > 3600000) valid = false;
            if (words.Count != 0)
            {
                var previous = words[^1];
                if (start < previous.Start) valid = false;
                if (enhanced || previous.Start + previous.Duration > start)
                    words[^1] = previous with { Duration = start - previous.Start };
            }
            int from = m.Index + m.Length;
            int to = i + 1 < matches.Count ? matches[i + 1].Index : raw.Length;
            if (to <= from) continue;
            words.Add(new(text.Length, to - from, start, duration));
            text.Append(raw, from, to - from);
        }
        string original = text.ToString();
        string clean = original.Trim();
        int trim = original.Length - original.TrimStart().Length;
        if (!valid || clean.Length == 0) return new(clean, "", [], time);
        for (int i = 0; i < words.Count; i++)
        {
            var word = words[i];
            int start = Math.Max(0, word.Index - trim);
            int end = Math.Min(clean.Length, word.Index + word.Length - trim);
            words[i] = word with { Index = start, Length = end - start };
        }
        return new(clean, "", words.Where(w => w.Length > 0).ToArray(), time);
    }
}
