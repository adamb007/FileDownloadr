using System.Globalization;
using FileDownloadr.Core.Streams.Mp4;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace FileDownloadr.Core.Streams.Subtitles;

/// <summary>
/// Reads TTML (W3C Timed Text, including IMSC and EBU-TT-D) into cues, and writes cues as a plain TTML document. Each
/// timed <c>p</c> (or timed <c>span</c> in an untimed one) is a cue; times nest (parallel timing), in clock or offset
/// form with the document's frame and tick rates. Italic, bold and underline (inline or by a referenced style) are
/// kept as WebVTT tags; other styling, regions and images are not read.
/// </summary>
internal static partial class Ttml
{
    private const string Namespace = "http://www.w3.org/ns/ttml";
    private const string StylingNamespace = "http://www.w3.org/ns/ttml#styling";
    private const string ParameterNamespace = "http://www.w3.org/ns/ttml#parameter";

    public static List<SubtitleCue> Read(byte[] data)
    {
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new MemoryStream(data), settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new StreamFormatException($"the subtitles (TTML) couldn't be read: {ex.Message}");
        }

        var root = document.Root;
        if (root is null || root.Name.LocalName != "tt")
            throw new StreamFormatException("the subtitles aren't a TTML document");

        var rates = Rates.Of(root);
        var styles = root.Descendants().Where(e => e.Name.LocalName == "style" && e.Parent?.Name.LocalName == "styling")
            .Select(e => (Id: e.Attribute(XNamespace.Xml + "id")?.Value, Style: e))
            .Where(s => s.Id is not null)
            .GroupBy(s => s.Id!)
            .ToDictionary(g => g.Key, g => g.First().Style, StringComparer.Ordinal);

        var cues = new List<SubtitleCue>();
        var body = root.Elements().FirstOrDefault(e => e.Name.LocalName == "body");
        if (body is not null)
            Walk(body, TimeSpan.Zero, null, rates, styles, cues);
        return cues;
    }

    /// <summary>Finds cues under <paramref name="element"/>, whose parent begins at <paramref name="parentBegin"/> and
    /// ends at <paramref name="parentEnd"/> (null: open-ended).</summary>
    private static void Walk(XElement element, TimeSpan parentBegin, TimeSpan? parentEnd, Rates rates, Dictionary<string, XElement> styles, List<SubtitleCue> cues)
    {
        var (begin, end) = Interval(element, parentBegin, parentEnd, rates);
        if (element.Name.LocalName == "p")
        {
            if (HasTiming(element) || !element.Descendants().Any(d => d.Name.LocalName == "span" && HasTiming(d)))
            {
                if (end is { } stop && stop > begin)
                    AddCue(cues, begin, stop, CueText(element, styles));
                return;
            }

            // Untimed paragraph whose spans are timed: each timed span is a cue (with the paragraph's styling).
            foreach (var span in element.Descendants().Where(d => d.Name.LocalName == "span" && HasTiming(d)))
            {
                var (spanBegin, spanEnd) = Interval(span, begin, end, rates);
                if (spanEnd is { } stop && stop > spanBegin)
                    AddCue(cues, spanBegin, stop, Wrap(element, styles, CueText(span, styles)));
            }

            return;
        }

        foreach (var child in element.Elements())
            Walk(child, begin, end, rates, styles, cues);
    }

    private static void AddCue(List<SubtitleCue> cues, TimeSpan begin, TimeSpan end, string text)
    {
        if (text.Trim().Length > 0)
            cues.Add(new SubtitleCue(begin, end, text));
    }

    private static bool HasTiming(XElement element) =>
        element.Attribute("begin") is not null || element.Attribute("end") is not null || element.Attribute("dur") is not null;

    private static (TimeSpan Begin, TimeSpan? End) Interval(XElement element, TimeSpan parentBegin, TimeSpan? parentEnd, Rates rates)
    {
        var begin = parentBegin + (Time(element.Attribute("begin")?.Value, rates) ?? TimeSpan.Zero);
        TimeSpan? end = Time(element.Attribute("end")?.Value, rates) is { } e ? parentBegin + e
            : Time(element.Attribute("dur")?.Value, rates) is { } d ? begin + d
            : parentEnd;
        if (end is { } stop && parentEnd is { } limit && stop > limit)
            end = limit;
        return (begin, end);
    }

    /// <summary>The text of a <c>p</c> or <c>span</c> as WebVTT cue text: &lt;br/&gt; as a new line, whitespace collapsed
    /// (unless xml:space="preserve"), italic, bold and underline as tags.</summary>
    private static string CueText(XElement element, Dictionary<string, XElement> styles)
    {
        var text = new StringBuilder();
        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XText run:
                    text.Append(Escape(Preserves(element) ? run.Value : Whitespace().Replace(run.Value, " ")));
                    break;
                case XElement { Name.LocalName: "br" }:
                    text.Append('\n');
                    break;
                case XElement { Name.LocalName: "span" } span:
                    text.Append(CueText(span, styles));
                    break;
            }
        }

        string result = string.Join('\n', text.ToString().Split('\n').Select(line => line.Trim()));
        return Wrap(element, styles, result);
    }

    private static string Wrap(XElement element, Dictionary<string, XElement> styles, string text)
    {
        if (text.Trim().Length == 0)
            return text;
        if (Style(element, styles, "textDecoration")?.Contains("underline", StringComparison.Ordinal) == true)
            text = $"<u>{text}</u>";
        if (Style(element, styles, "fontWeight") == "bold")
            text = $"<b>{text}</b>";
        if (Style(element, styles, "fontStyle") is "italic" or "oblique")
            text = $"<i>{text}</i>";
        return text;
    }

    /// <summary>A styling attribute set on the element itself, or by a style it refers to.</summary>
    private static string? Style(XElement element, Dictionary<string, XElement> styles, string name)
    {
        var attribute = XName.Get(name, StylingNamespace);
        if (element.Attribute(attribute)?.Value is { } own)
            return own.Trim();
        foreach (string id in (element.Attribute("style")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (styles.TryGetValue(id, out var style) && style.Attribute(attribute)?.Value is { } referenced)
                return referenced.Trim();
        }

        return null;
    }

    private static bool Preserves(XElement element) =>
        element.AncestorsAndSelf().Select(e => e.Attribute(XNamespace.Xml + "space")?.Value).FirstOrDefault(v => v is not null) == "preserve";

    private static string Escape(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>A TTML time expression: clock time ("00:00:01.500", "00:00:01:12" with frames) or an offset ("1.5s",
    /// "1500ms", "36f", "15000t", "0.5h", "2m").</summary>
    internal static TimeSpan? Time(string? value, Rates rates)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        value = value.Trim();
        var invariant = CultureInfo.InvariantCulture;

        var clock = ClockTime().Match(value);
        if (clock.Success)
        {
            double seconds = double.Parse(clock.Groups[1].Value, invariant) * 3600 + double.Parse(clock.Groups[2].Value, invariant) * 60
                + double.Parse(clock.Groups[3].Value + clock.Groups[4].Value, invariant);
            if (clock.Groups[5].Success)
                seconds += double.Parse(clock.Groups[5].Value, invariant) / rates.FrameRate;
            if (clock.Groups[6].Success)
                seconds += double.Parse(clock.Groups[6].Value, invariant) / rates.FrameRate / rates.SubFrameRate;
            return Seconds(seconds);
        }

        var offset = OffsetTime().Match(value);
        if (!offset.Success)
            throw new StreamFormatException($"the subtitles (TTML) have a time that can't be read (\"{value}\")");
        double count = double.Parse(offset.Groups[1].Value, invariant);
        return Seconds(offset.Groups[2].Value switch
        {
            "h" => count * 3600,
            "m" => count * 60,
            "s" => count,
            "ms" => count / 1000,
            "f" => count / rates.FrameRate,
            _ => count / rates.TickRate, // "t"
        });
    }

    private static TimeSpan Seconds(double seconds) =>
        double.IsFinite(seconds) && seconds is >= 0 and < 1e9 ? TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond))
            : throw new StreamFormatException("the subtitles (TTML) have a time out of range");

    /// <summary>A whole TTML document of <paramref name="cues"/> (WebVTT cue text: italic, bold and underline kept).</summary>
    public static string Write(IEnumerable<SubtitleCue> cues, string? language)
    {
        var text = new StringBuilder();
        text.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n")
            .Append("<tt xmlns=\"").Append(Namespace).Append("\" xmlns:tts=\"").Append(StylingNamespace)
            .Append("\" xml:lang=\"").Append(Attribute(string.IsNullOrEmpty(language) ? "und" : language)).Append("\">\n")
            .Append("  <body>\n    <div>\n");
        foreach (var cue in cues)
        {
            text.Append("      <p begin=\"").Append(ClockTime(cue.Start)).Append("\" end=\"").Append(ClockTime(cue.End)).Append("\">")
                .Append(Markup(cue.Text)).Append("</p>\n");
        }

        return text.Append("    </div>\n  </body>\n</tt>\n").ToString();
    }

    private static string ClockTime(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");

    /// <summary>WebVTT cue text as TTML content: lines joined by &lt;br/&gt;, &lt;i&gt;, &lt;b&gt;, &lt;u&gt; as styled
    /// spans, other tags dropped, everything else escaped.</summary>
    private static string Markup(string cueText)
    {
        var result = new StringBuilder();
        var open = new Stack<string>();
        int position = 0;
        foreach (Match tag in CueTag().Matches(cueText))
        {
            AppendText(result, cueText[position..tag.Index]);
            position = tag.Index + tag.Length;
            string name = tag.Groups[2].Value.ToLowerInvariant();
            string? style = name switch
            {
                "i" => "tts:fontStyle=\"italic\"",
                "b" => "tts:fontWeight=\"bold\"",
                "u" => "tts:textDecoration=\"underline\"",
                _ => null,
            };
            if (style is null)
                continue;
            if (tag.Groups[1].Value.Length == 0)
            {
                result.Append("<span ").Append(style).Append('>');
                open.Push(name);
            }
            else if (open.Contains(name))
            {
                while (open.Count > 0)
                {
                    result.Append("</span>");
                    if (open.Pop() == name)
                        break;
                }
            }
        }

        AppendText(result, cueText[position..]);
        while (open.TryPop(out _))
            result.Append("</span>");
        return result.ToString();
    }

    private static void AppendText(StringBuilder result, string cueText)
    {
        string[] lines = WebUtility.HtmlDecode(cueText).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                result.Append("<br/>");
            result.Append(Attribute(lines[i]));
        }
    }

    private static string Attribute(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>The document's timing parameters (TTML 7.2): frames, sub-frames and ticks per second.</summary>
    internal sealed record Rates(double FrameRate, double SubFrameRate, double TickRate)
    {
        public static Rates Of(XElement root)
        {
            var invariant = CultureInfo.InvariantCulture;
            string? Parameter(string name) => root.Attribute(XName.Get(name, ParameterNamespace))?.Value;
            static double Positive(string? text, double fallback) =>
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value > 0 && double.IsFinite(value) ? value : fallback;

            double frameRate = Positive(Parameter("frameRate"), 30);
            if (Parameter("frameRateMultiplier")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var numerator, var denominator]
                && double.TryParse(numerator, NumberStyles.Float, invariant, out double n) && double.TryParse(denominator, NumberStyles.Float, invariant, out double d)
                && n > 0 && d > 0)
            {
                frameRate *= n / d;
            }

            double subFrameRate = Positive(Parameter("subFrameRate"), 1);
            double tickRate = Positive(Parameter("tickRate"), Parameter("frameRate") is null ? 1 : frameRate * subFrameRate);
            return new Rates(frameRate, subFrameRate, tickRate);
        }
    }

    [GeneratedRegex(@"^(\d{2,}):(\d{2}):(\d{2})(\.\d+)?(?::(\d+)(?:\.(\d+))?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ClockTime();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)(h|m|s|ms|f|t)$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetTime();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<(/?)([A-Za-z]*)[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex CueTag();
}
