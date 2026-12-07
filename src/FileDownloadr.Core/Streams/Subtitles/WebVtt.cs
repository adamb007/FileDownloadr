using System.Globalization;
using FileDownloadr.Core.Streams.Mp4;
using System.Text;
using System.Text.RegularExpressions;

namespace FileDownloadr.Core.Streams.Subtitles;

/// <summary>A WebVTT file as read: its cues, the STYLE and REGION blocks before them, and HLS's timestamp map.</summary>
/// <param name="TimestampMap">HLS <c>X-TIMESTAMP-MAP</c>: the cue time (<c>LOCAL</c>) that plays at an MPEG-TS
/// timestamp (<c>MPEGTS</c>, 90 kHz).</param>
internal sealed record WebVttDocument(IReadOnlyList<SubtitleCue> Cues, IReadOnlyList<string> Blocks, (TimeSpan Local, long MpegTs)? TimestampMap);

/// <summary>Reads and writes WebVTT (W3C WebVTT). Cue text and settings are kept exactly as they were.</summary>
internal static partial class WebVtt
{
    public static WebVttDocument Read(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimStart('﻿').Split('\n');
        if (lines.Length == 0 || !lines[0].StartsWith("WEBVTT", StringComparison.Ordinal)
            || (lines[0].Length > 6 && lines[0][6] is not (' ' or '\t')))
        {
            throw new StreamFormatException("the subtitles aren't a WebVTT file");
        }

        (TimeSpan, long)? map = null;
        int i = 1;
        for (; i < lines.Length && lines[i].Length > 0; i++)
        {
            if (lines[i].StartsWith("X-TIMESTAMP-MAP=", StringComparison.Ordinal))
                map = ReadMap(lines[i]["X-TIMESTAMP-MAP=".Length..]);
        }

        var cues = new List<SubtitleCue>();
        var blocks = new List<string>();
        while (i < lines.Length)
        {
            if (lines[i].Length == 0)
            {
                i++;
                continue;
            }

            int start = i;
            while (i < lines.Length && lines[i].Length > 0)
                i++;
            var block = lines[start..i];

            int timing = Array.FindIndex(block, l => l.Contains("-->", StringComparison.Ordinal));
            if (timing is 0 or 1 && TryReadTiming(block[timing], out var from, out var to, out string settings))
            {
                cues.Add(new SubtitleCue(from, to, string.Join('\n', block[(timing + 1)..]), settings, timing == 1 ? block[0] : null));
            }
            else if (cues.Count == 0 && (block[0].StartsWith("STYLE", StringComparison.Ordinal) || block[0].StartsWith("REGION", StringComparison.Ordinal)))
            {
                blocks.Add(string.Join('\n', block));
            }

            // Anything else (NOTE comments, damaged cues) is left out.
        }

        return new WebVttDocument(cues, blocks, map);
    }

    /// <summary>A whole WebVTT file of <paramref name="cues"/>, after <paramref name="blocks"/> (STYLE, REGION).</summary>
    public static string Write(IEnumerable<SubtitleCue> cues, IEnumerable<string> blocks)
    {
        var text = new StringBuilder("WEBVTT\n");
        foreach (string block in blocks)
            text.Append('\n').Append(block).Append('\n');
        foreach (var cue in cues)
        {
            text.Append('\n');
            if (!string.IsNullOrEmpty(cue.Id))
                text.Append(cue.Id).Append('\n');
            text.Append(Time(cue.Start)).Append(" --> ").Append(Time(cue.End));
            if (cue.Settings.Length > 0)
                text.Append(' ').Append(cue.Settings);
            text.Append('\n');
            if (cue.Text.Length > 0)
                text.Append(cue.Text).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>"hh:mm:ss.ttt" (hours as many digits as needed).</summary>
    public static string Time(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");

    /// <summary>"00:01:02.500 --> 00:01:04.000 line:90% align:center".</summary>
    internal static bool TryReadTiming(string line, out TimeSpan start, out TimeSpan end, out string settings)
    {
        start = end = default;
        settings = "";
        int arrow = line.IndexOf("-->", StringComparison.Ordinal);
        if (arrow < 0 || !TryReadTime(line[..arrow].Trim(), out start))
            return false;
        string rest = line[(arrow + 3)..].Trim();
        int space = rest.IndexOfAny([' ', '\t']);
        string endText = space < 0 ? rest : rest[..space];
        settings = space < 0 ? "" : rest[(space + 1)..].Trim();
        return TryReadTime(endText, out end);
    }

    /// <summary>"mm:ss.ttt" or "h...h:mm:ss.ttt".</summary>
    internal static bool TryReadTime(string text, out TimeSpan time)
    {
        time = default;
        var match = TimePattern().Match(text);
        if (!match.Success)
            return false;
        var invariant = CultureInfo.InvariantCulture;
        long hours = match.Groups[1].Success ? long.Parse(match.Groups[1].Value, invariant) : 0;
        int minutes = int.Parse(match.Groups[2].Value, invariant), seconds = int.Parse(match.Groups[3].Value, invariant);
        int milliseconds = int.Parse(match.Groups[4].Value, invariant);
        if (minutes > 59 || seconds > 59 || hours > 1_000_000)
            return false;
        time = TimeSpan.FromHours(hours) + new TimeSpan(0, 0, minutes, seconds, milliseconds);
        return true;
    }

    /// <summary>"MPEGTS:900000,LOCAL:00:00:00.000" (in either order).</summary>
    private static (TimeSpan, long)? ReadMap(string value)
    {
        TimeSpan? local = null;
        long? mpegTs = null;
        foreach (string part in value.Split(','))
        {
            string item = part.Trim();
            if (item.StartsWith("LOCAL:", StringComparison.Ordinal) && TryReadTime(item[6..], out var time))
                local = time;
            else if (item.StartsWith("MPEGTS:", StringComparison.Ordinal) && long.TryParse(item[7..], NumberStyles.None, CultureInfo.InvariantCulture, out long ts))
                mpegTs = ts;
        }

        return local is { } l && mpegTs is { } m ? (l, m) : null;
    }

    [GeneratedRegex(@"^(?:(\d+):)?(\d{2}):(\d{2})\.(\d{3})$", RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();
}
