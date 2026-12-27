using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static partial class LrcParser
{
    [GeneratedRegex(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    internal static List<LyricLine> ForPlayback(LyricText? lyric, int offset)
    {
        var lines = Parse(lyric?.Lyric, lyric?.Translation);
        if (lines.Count == 0 && lyric?.Source == LocalMusic.EmbeddedSource)
            return lyric.Lyric.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(text => new LyricLine { Text = text, IsTimed = false, LineOpacity = 1 }).ToList();
        foreach (var line in lines) line.Time = TimeSpan.FromMilliseconds(Math.Max(0, line.Time.TotalMilliseconds + offset));
        return lines;
    }

    public static List<LyricLine> Parse(string? lrc, string? tlyric = null)
    {
        var mainEntries = ParseSingle(lrc, isTranslation: false);
        if (mainEntries.Count == 0)
            return [];

        var transEntries = ParseSingle(tlyric, isTranslation: true);
        var result = new List<LyricLine>(mainEntries.Count);

        // 两个列表均已按时间升序排列，用双指针 O(N + M) 零分配匹配译文（替代原 O(N*M) LINQ 扫描）
        int transCursor = 0;
        int transCount = transEntries.Count;

        foreach (var (time, text) in mainEntries)
        {
            string translation = string.Empty;
            if (transCount > 0)
            {
                while (transCursor < transCount && (time - transEntries[transCursor].Time).TotalMilliseconds > 400)
                    transCursor++;

                int bestIdx = -1;
                double bestDiff = 400.001;
                for (int j = transCursor; j < transCount; j++)
                {
                    double diff = Math.Abs((transEntries[j].Time - time).TotalMilliseconds);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestIdx = j;
                    }
                    else if ((transEntries[j].Time - time).TotalMilliseconds > 400)
                    {
                        break;
                    }
                }

                if (bestIdx >= 0 && !string.IsNullOrWhiteSpace(transEntries[bestIdx].Text))
                    translation = transEntries[bestIdx].Text;
            }

            result.Add(new LyricLine
            {
                Time = time,
                Text = text,
                Translation = translation
            });
        }

        return result;
    }

    private static List<(TimeSpan Time, string Text)> ParseSingle(string? raw, bool isTranslation)
    {
        var list = new List<(TimeSpan, string)>();
        if (string.IsNullOrWhiteSpace(raw))
            return list;

        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var matches = TimestampRegex().Matches(line);
            if (matches.Count == 0)
                continue;

            var text = TimestampRegex().Replace(line, string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            // 有些译文用 "//" 占空行（如词曲信息行），过滤掉避免显示无意义的 "//"
            if (isTranslation && (text == "//" || text == "/"))
                continue;

            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].ValueSpan);
                int sec = int.Parse(m.Groups[2].ValueSpan);
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].ValueSpan;
                    ms = frac.Length switch
                    {
                        1 => int.Parse(frac) * 100,
                        2 => int.Parse(frac) * 10,
                        _ => int.Parse(frac[..3])
                    };
                }
                list.Add((new TimeSpan(0, 0, min, sec, ms), text));
            }
        }

        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }
}
