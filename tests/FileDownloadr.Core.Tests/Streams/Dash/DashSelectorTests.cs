using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Dash;

namespace FileDownloadr.Core.Tests.Streams.Dash;

public sealed class DashSelectorTests
{
    private static readonly Uri Link = new("https://cdn.example.test/show/manifest.mpd");

    private const string Template = """<SegmentTemplate media="$RepresentationID$/$Number$.m4s" duration="2"/>""";

    private static DashManifest Parse(string sets, string type = "static") =>
        DashManifest.Parse($"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="{type}" mediaPresentationDuration="PT10S" availabilityStartTime="2026-01-01T00:00:00Z"><Period id="p">{sets}</Period></MPD>""", Link);

    private static string Video(params string[] representations) =>
        $"""<AdaptationSet mimeType="video/mp4">{Template}{string.Concat(representations)}</AdaptationSet>""";

    private static string Rep(string id, int height, long bandwidth, string codecs, double frameRate = 25) =>
        $"""<Representation id="{id}" height="{height}" width="{height * 16 / 9}" bandwidth="{bandwidth}" codecs="{codecs}" frameRate="{frameRate}"/>""";

    private static string Audio(string? lang, string codecs, long bandwidth, string id, string role = "") =>
        $"""<AdaptationSet mimeType="audio/mp4"{(lang is null ? "" : $" lang=\"{lang}\"")}>{role}{Template}<Representation id="{id}" bandwidth="{bandwidth}" codecs="{codecs}"/></AdaptationSet>""";

    private const string Main = """<Role schemeIdUri="urn:mpeg:dash:role:2011" value="main"/>""";

    [Fact]
    public void Qualities_AreRanked_ByPicture_ThenFrameRate_ThenMp4Codecs_ThenBitRate()
    {
        var manifest = Parse(
            Video(Rep("720", 720, 3_000_000, "avc1.64001f"), Rep("1080vp9", 1080, 4_000_000, "vp09.00.40.08"), Rep("1080", 1080, 6_000_000, "avc1.640028"),
                Rep("1080hi", 1080, 9_000_000, "avc1.640028"), Rep("1080p60", 1080, 8_000_000, "avc1.640028", 60), Rep("360", 360, 800_000, "avc1.4d401e"))
            + Video(Rep("2160av1", 2160, 12_000_000, "av01.0.12M.08"))
            + Audio("en", "mp4a.40.2", 128_000, "aac"));

        var ranked = DashSelector.Rank(manifest.Periods[0]);

        Assert.Equal(["2160av1", "1080p60", "1080hi", "1080", "1080vp9", "720", "360"], ranked.Select(r => r.Representation.Id));
    }

    [Fact]
    public void TheMp4CodecsAreChosen_ForTheSamePicture()
    {
        var manifest = Parse(Video(Rep("vp9", 1080, 9_000_000, "vp09.00.40.08"), Rep("avc", 1080, 5_000_000, "avc1.640028"))
            + Audio("en", "opus", 160_000, "opus") + Audio("en", "mp4a.40.2", 128_000, "aac"));

        var chosen = DashSelector.Choose(manifest, "en");

        Assert.Equal(("avc", "aac"), (chosen.Main.Id, chosen.Audio!.Id));
        Assert.Equal(StreamContainer.Mp4, chosen.Container);
        Assert.Equal(["avc1.640028", "mp4a.40.2"], chosen.Codecs);
    }

    [Fact]
    public void Audio_MatchesTheVideosFamily_WhenTheLanguageAndRoleAreTheSame()
    {
        var manifest = Parse(Video(Rep("vp9", 1080, 4_000_000, "vp09.00.40.08"))
            + Audio("en", "mp4a.40.2", 256_000, "aac") + Audio("en", "opus", 128_000, "opus"));
        var period = manifest.Periods[0];
        var (set, vp9) = DashSelector.Rank(period)[0];

        var chosen = DashSelector.Select(period, set, vp9, "en");

        Assert.Equal("opus", chosen.Audio!.Id);
        Assert.Equal(StreamContainer.WebM, chosen.Container);
    }

    [Fact]
    public void Audio_IsInTheUsersLanguage_ThenTheMainOne_ThenTheBest()
    {
        string sets = Video(Rep("v", 720, 1, "avc1.64001f"))
            + Audio("fr", "mp4a.40.2", 192_000, "fr")
            + Audio("eng", "mp4a.40.2", 64_000, "en-low")
            + Audio("en", "mp4a.40.2", 96_000, "en-commentary", """<Role schemeIdUri="urn:mpeg:dash:role:2011" value="commentary"/>""")
            + Audio("en", "mp4a.40.2", 32_000, "en-main", Main)
            + Audio("de", "mp4a.40.2", 64_000, "de-main", Main);
        var manifest = Parse(sets);

        Assert.Equal("en-main", DashSelector.Choose(manifest, "en-GB").Audio!.Id);
        Assert.Equal("fr", DashSelector.Choose(manifest, "fr").Audio!.Id);
        Assert.Equal("de-main", DashSelector.Choose(manifest, "ja").Audio!.Id); // Nothing in Japanese: the main one.
        Assert.Equal("en-low", DashSelector.Choose(Parse(Video(Rep("v", 720, 1, "avc1.64001f")) + Audio("fr", "mp4a.40.2", 192_000, "fr") + Audio("eng", "mp4a.40.2", 64_000, "en-low")), "en").Audio!.Id);
    }

    [Fact]
    public void InTheUsersLanguage_AudioThatKeepsTheFileMp4_BeatsTheMainRole_ButNotCommentary()
    {
        // As Shaka's "angel one" offers it: English AAC with no role, and English Opus marked main.
        string video = Video(Rep("avc", 360, 1_000_000, "avc1.4d4015"));
        var manifest = Parse(video + Audio("en", "opus", 84_000, "en-opus", Main) + Audio("es", "mp4a.40.2", 130_000, "es-aac") + Audio("en", "mp4a.40.2", 130_000, "en-aac"));
        var commentary = Parse(video + Audio("en", "opus", 84_000, "en-opus", Main)
            + Audio("en", "mp4a.40.2", 130_000, "en-commentary", """<Role schemeIdUri="urn:mpeg:dash:role:2011" value="commentary"/>"""));

        Assert.Equal("en-aac", DashSelector.Choose(manifest, "en").Audio!.Id);
        Assert.Equal(StreamContainer.Mp4, DashSelector.Choose(manifest, "en").Container);
        Assert.Equal("en-opus", DashSelector.Choose(manifest, "ja").Audio!.Id); // No Japanese: the main audio, whatever its codec.
        Assert.Equal("en-opus", DashSelector.Choose(commentary, "en").Audio!.Id);
    }

    [Fact]
    public void AudioInsideTheVideo_NeedsNoOther()
    {
        var manifest = Parse(Video(Rep("muxed", 720, 3_000_000, "avc1.64001f,mp4a.40.2")) + Audio("en", "mp4a.40.2", 128_000, "aac"));

        var chosen = DashSelector.Choose(manifest);

        Assert.Equal("muxed", chosen.Main.Id);
        Assert.Null(chosen.Audio);
    }

    [Fact]
    public void TrickModeThumbnailAndSubtitleSets_AreNeverChosen()
    {
        var manifest = Parse(
            """<AdaptationSet mimeType="video/mp4"><EssentialProperty schemeIdUri="http://dashif.org/guidelines/trickmode" value="1"/>""" + Template + Rep("trick", 2160, 100_000, "avc1.640033") + "</AdaptationSet>"
            + """<AdaptationSet contentType="image" mimeType="image/jpeg">""" + Template + """<Representation id="thumbs" bandwidth="10000" width="3200" height="1800"/></AdaptationSet>"""
            + Video(Rep("real", 720, 3_000_000, "avc1.64001f"))
            + """<AdaptationSet mimeType="application/mp4" lang="en">""" + Template + """<Representation id="subs" bandwidth="1000" codecs="stpp"/></AdaptationSet>""");

        Assert.Equal(["real"], DashSelector.Rank(manifest.Periods[0]).Select(r => r.Representation.Id));
    }

    [Fact]
    public void AnAudioOnlyStream_OffersItsAudio()
    {
        var manifest = Parse(Audio("de", "mp4a.40.2", 320_000, "de") + Audio("en", "mp4a.40.2", 64_000, "en-low") + Audio("en", "mp4a.40.2", 128_000, "en-high"));

        var ranked = DashSelector.Rank(manifest.Periods[0], "en");
        var chosen = DashSelector.Choose(manifest, "en", maxHeight: 360);

        Assert.Equal(["en-high", "en-low", "de"], ranked.Select(r => r.Representation.Id));
        Assert.Equal(("en-high", null), (chosen.Main.Id, chosen.Audio));
        Assert.False(chosen.Main.HasVideo);
    }

    [Fact]
    public void AMaximumHeight_PicksTheBestThatFits_OrElseTheSmallest()
    {
        var manifest = Parse(Video(Rep("1080", 1080, 6_000_000, "avc1.640028"), Rep("720", 720, 3_000_000, "avc1.64001f"), Rep("480", 480, 1_500_000, "avc1.64001e")));

        Assert.Equal("720", DashSelector.Choose(manifest, maxHeight: 720).Main.Id);
        Assert.Equal("720", DashSelector.Choose(manifest, maxHeight: 1000).Main.Id);
        Assert.Equal("480", DashSelector.Choose(manifest, maxHeight: 200).Main.Id);
        Assert.Equal("1080", DashSelector.Choose(manifest).Main.Id);
    }

    [Fact]
    public void ALiveStream_OffersTheLatestPeriod_AndAStaticOneTheFirst()
    {
        string periods = $"""
            <Period id="a" start="PT0S">{Video(Rep("old", 480, 1, "avc1.64001e"))}</Period>
            <Period id="b" start="PT5S">{Video(Rep("new", 720, 1, "avc1.64001f"))}</Period>
            """;
        DashManifest Make(string type) =>
            DashManifest.Parse($"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="{type}" mediaPresentationDuration="PT10S" availabilityStartTime="2026-01-01T00:00:00Z">{periods}</MPD>""", Link);

        Assert.Equal("old", DashSelector.Choose(Make("static")).Main.Id);
        Assert.Equal("new", DashSelector.Choose(Make("dynamic")).Main.Id);
    }

    [Fact]
    public void AManifestWithNothingToDownload_SaysSo()
    {
        var manifest = Parse("""<AdaptationSet mimeType="application/mp4">""" + Template + """<Representation id="subs" bandwidth="1000" codecs="wvtt"/></AdaptationSet>""");

        Assert.Contains("no video or audio", Assert.Throws<DashManifestException>(() => DashSelector.Choose(manifest)).Message);
    }

    [Fact]
    public void AChosenRepresentation_IsFoundAgain_ById_OrByPositionAndClosestPicture()
    {
        var first = Parse(Video(Rep("a", 1080, 6_000_000, "avc1.640028"), Rep("b", 720, 3_000_000, "avc1.64001f")) + Audio("en", "mp4a.40.2", 128_000, "en"));
        var period = first.Periods[0];
        var key = DashRepresentationKey.For(period, period.AdaptationSets[0], period.AdaptationSets[0].Representations[1]);
        var audioKey = DashRepresentationKey.For(period, period.AdaptationSets[1], period.AdaptationSets[1].Representations[0]);

        // An advert period: other ids, and its audio in another set position.
        var advert = Parse(Audio("en", "mp4a.40.2", 96_000, "ad-audio") + Video(Rep("x", 1080, 5_000_000, "avc1.640028"), Rep("y", 720, 2_500_000, "avc1.64001f"), Rep("z", 480, 1_000_000, "avc1.64001e"))).Periods[0];

        Assert.Equal((0, 720, DashContentType.Video), (key.AdaptationSetPosition, key.Height, key.ContentType));
        Assert.Same(period.AdaptationSets[0].Representations[1], key.FindIn(period));
        Assert.Equal("y", key.FindIn(advert)!.Id);
        Assert.Equal("ad-audio", audioKey.FindIn(advert)!.Id);
        Assert.Null(audioKey.FindIn(Parse(Video(Rep("v", 720, 1, "avc1.64001f"))).Periods[0])); // A period without audio.
    }

    [Fact]
    public void AKeyWithoutAnId_FindsTheSameOne()
    {
        var manifest = DashManifest.Parse("""
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT10S"><Period>
              <AdaptationSet mimeType="video/mp4"><SegmentTemplate media="$Bandwidth$/$Number$.m4s" duration="2"/>
                <Representation bandwidth="6000000" height="1080" codecs="avc1.640028"/>
                <Representation bandwidth="3000000" height="720" codecs="avc1.64001f"/>
              </AdaptationSet>
            </Period></MPD>
            """, Link);
        var period = manifest.Periods[0];
        var key = DashRepresentationKey.For(period, period.AdaptationSets[0], period.AdaptationSets[0].Representations[1]);

        Assert.Null(key.Id);
        Assert.Same(period.AdaptationSets[0].Representations[1], key.FindIn(period));
    }
}
