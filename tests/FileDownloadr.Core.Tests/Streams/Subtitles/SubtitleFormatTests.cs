using System.Xml.Linq;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Subtitles;

namespace FileDownloadr.Core.Tests.Streams.Subtitles;

public sealed class SubtitleFormatTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));

    // WebVTT

    [Fact]
    public void WebVtt_IsRead_WithItsCues_Blocks_AndTimestampMap()
    {
        var document = WebVtt.Read("""
            WEBVTT - a title
            X-TIMESTAMP-MAP=LOCAL:00:00:00.000,MPEGTS:900000

            STYLE
            ::cue { color: yellow }

            NOTE a comment, left out

            intro
            00:00:01.000 --> 00:00:02.500 line:90% align:center
            <i>Hello</i> &amp; welcome
            second line

            01:00:00.250 --> 01:00:01.000
            Later

            12:34.500 --> 12:35.000
            Short form
            """.Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.Equal((TimeSpan.Zero, 900_000L), document.TimestampMap);
        Assert.Equal(["STYLE\n::cue { color: yellow }"], document.Blocks);
        Assert.Equal(3, document.Cues.Count);
        Assert.Equal(new SubtitleCue(S(1), S(2.5), "<i>Hello</i> &amp; welcome\nsecond line", "line:90% align:center", "intro"), document.Cues[0]);
        Assert.Equal(new SubtitleCue(S(3600.25), S(3601), "Later"), document.Cues[1]);
        Assert.Equal(S(754.5), document.Cues[2].Start);
    }

    [Theory]
    [InlineData("WEBVTTX\n")]
    [InlineData("1\n00:00:01,000 --> 00:00:02,000\nSubRip\n")]
    [InlineData("")]
    public void SomethingElse_IsNotReadAsWebVtt(string text) =>
        Assert.Throws<StreamFormatException>(() => WebVtt.Read(text));

    [Fact]
    public void WebVtt_IsWritten_AndReadsBackTheSame()
    {
        SubtitleCue[] cues = [new(S(1), S(2.5), "<b>One</b>", "line:0", "a"), new(S(3725.042), S(3726), "Two\nlines")];

        string text = WebVtt.Write(cues, ["STYLE\n::cue { color: lime }"]);

        Assert.StartsWith("WEBVTT\n\nSTYLE\n::cue { color: lime }\n\na\n00:00:01.000 --> 00:00:02.500 line:0\n<b>One</b>\n", text, StringComparison.Ordinal);
        Assert.Contains("01:02:05.042 --> 01:02:06.000\nTwo\nlines\n", text, StringComparison.Ordinal);
        Assert.Equal(cues, WebVtt.Read(text).Cues);
    }

    // SubRip

    [Fact]
    public void SubRip_IsNumbered_WithCommaTimes_AndOnlyTheTagsItKnows()
    {
        string text = Srt.Write([
            new SubtitleCue(S(1), S(2.5), "<v Bob><i>Hello</i></v> &amp; <c.loud>welcome</c> &lt;3", "line:0"),
            new SubtitleCue(S(3), S(4), "<00:00:03.500>Karaoke\n\nwith a blank line"),
            new SubtitleCue(S(5), S(6), "<ruby>漢<rt>kan</rt></ruby>"),
            new SubtitleCue(S(7), S(8), "<c></c>"), // Nothing left to show: left out.
        ]);

        Assert.Equal(
            "1\r\n00:00:01,000 --> 00:00:02,500\r\n<i>Hello</i> & welcome <3\r\n\r\n" +
            "2\r\n00:00:03,000 --> 00:00:04,000\r\nKaraoke\r\nwith a blank line\r\n\r\n" +
            "3\r\n00:00:05,000 --> 00:00:06,000\r\n漢kan\r\n",
            text);
    }

    // TTML

    [Fact]
    public void Ttml_IsRead_WithNestedTimes_LineBreaks_AndStyles()
    {
        byte[] data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Streams", "Samples", "subtitles", "imsc.ttml"));

        var cues = Ttml.Read(data);

        Assert.Equal([new SubtitleCue(S(1), S(2.5), "Hello\nworld"), new SubtitleCue(S(3), S(4), "<i>Again</i>")], cues);
    }

    [Fact]
    public void TtmlTimes_InEveryForm_AreRead()
    {
        var rates = new Ttml.Rates(25, 2, 1000);

        Assert.Equal(S(3723.5), Ttml.Time("01:02:03.5", rates));
        Assert.Equal(S(3723 + 10 / 25.0), Ttml.Time("01:02:03:10", rates));
        Assert.Equal(S(3723 + 10 / 25.0 + 1 / 50.0), Ttml.Time("01:02:03:10.1", rates));
        Assert.Equal(S(5400), Ttml.Time("1.5h", rates));
        Assert.Equal(S(90), Ttml.Time("1.5m", rates));
        Assert.Equal(S(1.25), Ttml.Time("1.25s", rates));
        Assert.Equal(S(0.25), Ttml.Time("250ms", rates));
        Assert.Equal(S(2), Ttml.Time("50f", rates));
        Assert.Equal(S(1.5), Ttml.Time("1500t", rates));
        Assert.Null(Ttml.Time(" ", rates));
        Assert.Throws<StreamFormatException>(() => Ttml.Time("soon", rates));
    }

    [Fact]
    public void TtmlRates_ComeFromTheDocument()
    {
        var root = XElement.Parse("""<tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttp="http://www.w3.org/ns/ttml#parameter" ttp:frameRate="30" ttp:frameRateMultiplier="1000 1001"/>""");

        var rates = Ttml.Rates.Of(root);

        Assert.Equal(30 * 1000 / 1001.0, rates.FrameRate, 6);
        Assert.Equal(rates.FrameRate, rates.TickRate, 6); // Ticks follow the frame rate when it is given.
        Assert.Equal(1, Ttml.Rates.Of(XElement.Parse("""<tt xmlns="http://www.w3.org/ns/ttml"/>""")).TickRate);
    }

    [Fact]
    public void TtmlSpans_TimedInsideAnUntimedParagraph_AreCuesOfTheirOwn()
    {
        var cues = Ttml.Read("""
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:tts="http://www.w3.org/ns/ttml#styling">
              <body><div>
                <p tts:fontWeight="bold"><span begin="1s" end="2s">First</span><span begin="2s" end="3s"> Second </span></p>
                <p begin="4s">No end, so not shown</p>
                <p begin="5s" end="6s" xml:space="preserve">  kept   spaces </p>
                <p begin="7s" end="8s"><span tts:textDecoration="underline">under</span>   lined
                  text</p>
              </div></body>
            </tt>
            """u8.ToArray());

        Assert.Equal(
        [
            new SubtitleCue(S(1), S(2), "<b>First</b>"),
            new SubtitleCue(S(2), S(3), "<b>Second</b>"),
            new SubtitleCue(S(5), S(6), "kept   spaces"),
            new SubtitleCue(S(7), S(8), "<u>under</u> lined text"),
        ], cues);
    }

    [Fact]
    public void Ttml_IsWritten_AndReadsBackTheSame()
    {
        SubtitleCue[] cues = [new(S(1), S(2), "<i>Tom &amp; Jerry</i>\n<b>&lt;3</b>"), new(S(3661.5), S(3662), "<c.x>plain</c>")];

        string text = Ttml.Write(cues, "en-GB");

        Assert.Contains("xml:lang=\"en-GB\"", text, StringComparison.Ordinal);
        Assert.Contains("<p begin=\"00:00:01.000\" end=\"00:00:02.000\"><span tts:fontStyle=\"italic\">Tom &amp; Jerry</span><br/><span tts:fontWeight=\"bold\">&lt;3</span></p>", text, StringComparison.Ordinal);
        Assert.Equal([cues[0], cues[1] with { Text = "plain" }], Ttml.Read(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void DamagedTtml_IsNotRead() =>
        Assert.Throws<StreamFormatException>(() => Ttml.Read("<tt xmlns=\"http://www.w3.org/ns/ttml\"><body>"u8.ToArray()));
}
