using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace FileDownloadr.Core.Streams.Subtitles;

/// <summary>
/// Writes SubRip (<c>.srt</c>): numbered cues, "hh:mm:ss,ttt" times and plain text. Of WebVTT's tags only
/// &lt;i&gt;, &lt;b&gt; and &lt;u&gt; are kept (players that read SubRip understand those); voices, classes, ruby and
/// timestamps inside a cue are left out, and escapes such as &amp;amp; are written as the characters they stand for.
/// Positions and cue settings are lost.
/// </summary>
internal static partial class Srt
{
    public static string Write(IEnumerable<SubtitleCue> cues)
    {
        var text = new StringBuilder();
        int number = 0;
        foreach (var cue in cues)
        {
            string body = PlainText(cue.Text);
            if (body.Length == 0)
                continue;
            if (number > 0)
                text.Append("\r\n");
            text.Append(++number).Append("\r\n")
                .Append(Time(cue.Start)).Append(" --> ").Append(Time(cue.End)).Append("\r\n")
                .Append(body.Replace("\n", "\r\n", StringComparison.Ordinal)).Append("\r\n");
        }

        return text.ToString();
    }

    public static string Time(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}");

    /// <summary>WebVTT cue text as SubRip text: &lt;i&gt;, &lt;b&gt;, &lt;u&gt; kept, other tags dropped, escapes decoded,
    /// blank lines removed (a blank line would end the cue).</summary>
    internal static string PlainText(string cueText)
    {
        string text = Tag().Replace(cueText, match =>
        {
            string name = match.Groups[2].Value.ToLowerInvariant();
            return name is "i" or "b" or "u" ? $"<{match.Groups[1].Value}{name}>" : "";
        });
        text = WebUtility.HtmlDecode(text);
        var lines = text.Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0);
        return string.Join('\n', lines);
    }

    /// <summary>A start or end tag (with its class and annotation), or a timestamp tag.</summary>
    [GeneratedRegex(@"<(/?)([A-Za-z]*)[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
}
