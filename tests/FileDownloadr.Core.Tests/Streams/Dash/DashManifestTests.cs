using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Dash;

namespace FileDownloadr.Core.Tests.Streams.Dash;

public sealed class DashManifestTests
{
    private static readonly Uri Link = new("https://cdn.example.test/films/show/manifest.mpd?token=abc");
    private static readonly DateTimeOffset Never = DateTimeOffset.UnixEpoch;

    private static string Sample(string path) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Streams", "Samples", "dash", path));

    private static DashManifest Parse(string xml, Uri? uri = null) => DashManifest.Parse(xml, uri ?? Link);

    private static string Mpd(string inside, string attributes = "type=\"static\" mediaPresentationDuration=\"PT10S\"") =>
        $"<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" {attributes}>{inside}</MPD>";

    private static DashRepresentation Only(DashManifest manifest) =>
        Assert.Single(Assert.Single(Assert.Single(manifest.Periods).AdaptationSets).Representations);

    private static List<DashSegment> Segments(DashManifest manifest, DateTimeOffset? now = null, int period = 0, int set = 0, int representation = 0) =>
        DashSegments.List(manifest, manifest.Periods[period], manifest.Periods[period].AdaptationSets[set].Representations[representation], now ?? Never);

    [Fact]
    public void AStaticManifest_GivesItsPeriodsSetsAndRepresentations()
    {
        var manifest = Parse(Sample("clear.mpd"));

        Assert.False(manifest.IsDynamic);
        Assert.Equal(TimeSpan.FromSeconds(130), manifest.MediaPresentationDuration);
        var period = Assert.Single(manifest.Periods);
        Assert.Equal(("1", TimeSpan.Zero, TimeSpan.FromSeconds(130)), (period.Id, period.Start, period.Duration));
        Assert.Equal([DashContentType.Video, DashContentType.Audio], period.AdaptationSets.Select(s => s.ContentType));
        var video = period.AdaptationSets[0].Representations[0];
        Assert.Equal(("v1080", 5_000_000L, 1920, 1080), (video.Id, video.Bandwidth, video.Width, video.Height));
        Assert.Equal(["avc1.640028"], video.Codecs);
        Assert.Equal("video/mp4", video.MimeType);
        var file = Assert.IsType<DashBaseAddressing>(video.Segments);
        Assert.Equal(new Uri("https://cdn.example.test/films/show/video_1080.mp4"), file.Uri);
        Assert.Equal(new StreamByteRange(800, 701), file.IndexRange);
        Assert.Equal(new DashInit(file.Uri, new StreamByteRange(0, 800)), file.Init);
        var audio = period.AdaptationSets[1];
        Assert.Equal("en", audio.Language);
        Assert.Equal(48000, audio.Representations[0].AudioSamplingRate);
    }

    [Fact]
    public void AttributesAndSegmentInformation_AreInherited_RepresentationFirst()
    {
        var manifest = Parse(Mpd("""
            <Period>
              <SegmentTemplate timescale="1000" duration="2000" startNumber="5" media="p/$RepresentationID$/$Number$.m4s"/>
              <AdaptationSet mimeType="video/mp4" codecs="avc1.4d401f" width="1280" height="720" frameRate="30000/1001">
                <SegmentTemplate initialization="i/$RepresentationID$.mp4" presentationTimeOffset="500"/>
                <Representation id="a" bandwidth="1000"/>
                <Representation id="b" bandwidth="2000" height="1080" width="1920" frameRate="50" codecs="hvc1.1.6.L120.90">
                  <SegmentTemplate duration="4000" media="r/$RepresentationID$-$Number%03d$.m4s"/>
                </Representation>
              </AdaptationSet>
            </Period>
            """));

        var set = manifest.Periods[0].AdaptationSets[0];
        var (a, b) = (set.Representations[0], set.Representations[1]);
        Assert.Equal(DashContentType.Video, set.ContentType);
        Assert.Equal((1280, 720, "avc1.4d401f"), (a.Width, a.Height, Assert.Single(a.Codecs)));
        Assert.Equal(30000 / 1001.0, a.FrameRate!.Value, 6);
        Assert.Equal((1920, 1080, 50.0, "hvc1.1.6.L120.90"), (b.Width, b.Height, b.FrameRate, Assert.Single(b.Codecs)));

        var templateA = Assert.IsType<DashTemplateAddressing>(a.Segments);
        Assert.Equal((1000UL, 2000UL, 5L, 500UL), (templateA.Timescale, templateA.Duration, templateA.StartNumber, templateA.PresentationTimeOffset));
        Assert.Equal(new Uri("https://cdn.example.test/films/show/i/a.mp4"), templateA.Init!.Uri);
        var templateB = Assert.IsType<DashTemplateAddressing>(b.Segments);
        Assert.Equal((1000UL, 4000UL, "r/$RepresentationID$-$Number%03d$.m4s"), (templateB.Timescale, templateB.Duration, templateB.Media));
        Assert.Equal(new Uri("https://cdn.example.test/films/show/i/b.mp4"), templateB.Init!.Uri);

        Assert.Equal(
            ["https://cdn.example.test/films/show/r/b-005.m4s", "https://cdn.example.test/films/show/r/b-006.m4s", "https://cdn.example.test/films/show/r/b-007.m4s"],
            Segments(manifest, representation: 1).Select(s => s.Uri.ToString()));
        Assert.Equal(5, Segments(manifest).Count);
        Assert.Equal("https://cdn.example.test/films/show/p/a/5.m4s", Segments(manifest)[0].Uri.ToString());
    }

    [Fact]
    public void BaseUrls_AreResolvedAtEveryLevel_AgainstWhereTheManifestReallyCameFrom()
    {
        string xml = Mpd("""
            <BaseURL>media/</BaseURL>
            <Period>
              <BaseURL>p1/</BaseURL>
              <AdaptationSet mimeType="video/mp4">
                <BaseURL>video/</BaseURL>
                <BaseURL>https://backup.example.test/never/</BaseURL>
                <SegmentTemplate media="$Number$.m4s" initialization="init.mp4" duration="5"/>
                <Representation id="1" bandwidth="1"><BaseURL>hd/</BaseURL></Representation>
                <Representation id="2" bandwidth="1"><BaseURL>https://other.example.test/abs/</BaseURL></Representation>
                <Representation id="3" bandwidth="1"><BaseURL>/root/</BaseURL></Representation>
              </AdaptationSet>
            </Period>
            """);
        var redirected = new Uri("https://edge7.example.test/a/b/manifest.mpd");

        var reps = Parse(xml, redirected).Periods[0].AdaptationSets[0].Representations;

        Assert.Equal(new Uri("https://edge7.example.test/a/b/media/p1/video/hd/"), reps[0].BaseUrl);
        Assert.Equal(new Uri("https://edge7.example.test/a/b/media/p1/video/hd/init.mp4"), ((DashTemplateAddressing)reps[0].Segments).Init!.Uri);
        Assert.Equal(new Uri("https://other.example.test/abs/"), reps[1].BaseUrl);
        Assert.Equal(new Uri("https://edge7.example.test/root/"), reps[2].BaseUrl);
        var manifest = Parse(xml, redirected);
        Assert.Equal("https://other.example.test/abs/1.m4s", Segments(manifest, representation: 1)[0].Uri.ToString());
    }

    [Fact]
    public void ATemplate_FillsInEveryIdentifier()
    {
        Assert.Equal("v1/00042/42/$/7000000/7000000.m4s", DashTemplate.Format("$RepresentationID$/$Number%05d$/$Number$/$$/$Time$/$Bandwidth%03d$.m4s", "v1", 7_000_000, 42, 7_000_000));
        Assert.Throws<DashManifestException>(() => DashTemplate.Format("$Number$", "v", 1, null, 5));
        Assert.Throws<DashManifestException>(() => DashTemplate.Format("$SubNumber$", "v", 1, 1, 5));
        Assert.Throws<DashManifestException>(() => DashTemplate.Format("$Number%x$", "v", 1, 1, 5));
        Assert.Throws<DashManifestException>(() => DashTemplate.Format("$Number", "v", 1, 1, 5));
    }

    [Fact]
    public void ATemplateWithATimeline_ListsEachPiece_RepeatsIncluded_TimedByTheTimeline()
    {
        var manifest = Parse(Mpd("""
            <Period>
              <AdaptationSet mimeType="audio/mp4">
                <SegmentTemplate timescale="48000" media="a/$Time$.m4s" initialization="a/init.mp4" presentationTimeOffset="96000" startNumber="10">
                  <SegmentTimeline>
                    <S t="96000" d="96000" r="2"/>
                    <S d="48000"/>
                    <S t="480000" d="96000" r="-1"/>
                  </SegmentTimeline>
                </SegmentTemplate>
                <Representation id="en" bandwidth="128000" codecs="mp4a.40.2"/>
              </AdaptationSet>
            </Period>
            """, "type=\"static\" mediaPresentationDuration=\"PT12S\""));

        var segments = Segments(manifest);

        Assert.Equal(DashContentType.Audio, manifest.Periods[0].AdaptationSets[0].ContentType);
        Assert.Equal(
            ["96000", "192000", "288000", "384000", "480000", "576000"], // r=-1 runs to the period's end (12 s).
            segments.Select(s => s.Uri.Segments[^1].Replace(".m4s", "", StringComparison.Ordinal)));
        Assert.Equal([0.0, 2, 4, 6, 8, 10], segments.Select(s => s.Start.TotalSeconds)); // A gap from 7 s to 8 s.
        Assert.Equal([2.0, 2, 2, 1, 2, 2], segments.Select(s => s.Duration.TotalSeconds));
        Assert.Equal(segments.Select(s => s.Start.Ticks), segments.Select(s => s.Key)); // Keys: start times, growing.
    }

    [Fact]
    public void ATimelineWithNumbers_UsesThem()
    {
        var manifest = Parse(Mpd("""
            <Period><AdaptationSet mimeType="video/mp4">
              <SegmentTemplate timescale="10" media="$Number$.m4s" startNumber="3">
                <SegmentTimeline><S t="0" d="20" r="1"/><S n="100" d="20"/></SegmentTimeline>
              </SegmentTemplate>
              <Representation id="v" bandwidth="1"/>
            </AdaptationSet></Period>
            """));

        Assert.Equal(["3.m4s", "4.m4s", "100.m4s"], Segments(manifest).Select(s => s.Uri.Segments[^1]));
    }

    [Fact]
    public void ATemplateWithADuration_HasAsManyPiecesAsThePeriodNeeds()
    {
        var manifest = Parse(Mpd("""
            <Period duration="PT9.5S"><AdaptationSet mimeType="video/mp4">
              <SegmentTemplate timescale="1000" duration="2000" media="$Number$.m4s"/>
              <Representation id="v" bandwidth="1"/>
            </AdaptationSet></Period>
            """, "type=\"static\""));

        var segments = Segments(manifest);

        Assert.Equal(["1.m4s", "2.m4s", "3.m4s", "4.m4s", "5.m4s"], segments.Select(s => s.Uri.Segments[^1]));
        Assert.Equal(TimeSpan.FromSeconds(8), segments[^1].Start);
    }

    [Fact]
    public void ASegmentList_GivesItsPiecesAndRanges()
    {
        var manifest = Parse(Mpd("""
            <Period><AdaptationSet mimeType="video/mp4">
              <Representation id="v" bandwidth="1">
                <BaseURL>video.mp4</BaseURL>
                <SegmentList timescale="90000" duration="180000">
                  <Initialization sourceURL="init.mp4"/>
                  <SegmentURL media="s1.m4s"/>
                  <SegmentURL mediaRange="100-199"/>
                  <SegmentURL media="https://other.example.test/s3.m4s" mediaRange="0-9"/>
                </SegmentList>
              </Representation>
            </AdaptationSet></Period>
            """));

        var list = Assert.IsType<DashListAddressing>(Only(manifest).Segments);
        var segments = Segments(manifest);

        Assert.Equal(new DashInit(new Uri("https://cdn.example.test/films/show/init.mp4"), null), list.Init);
        Assert.Equal(
            [("https://cdn.example.test/films/show/s1.m4s", null), ("https://cdn.example.test/films/show/video.mp4", new StreamByteRange(100, 100)), ("https://other.example.test/s3.m4s", new StreamByteRange(0, 10))],
            segments.Select(s => (s.Uri.ToString(), s.Range)));
        Assert.Equal([0.0, 2, 4], segments.Select(s => s.Start.TotalSeconds));
    }

    [Fact]
    public void ARepresentationWithNoAddressing_IsOneFile()
    {
        var manifest = Parse(Mpd("""<Period><AdaptationSet mimeType="audio/mp4"><Representation id="a" bandwidth="1"><BaseURL>song.m4a</BaseURL></Representation></AdaptationSet></Period>"""));

        var file = Assert.IsType<DashBaseAddressing>(Only(manifest).Segments);

        Assert.Equal((new Uri("https://cdn.example.test/films/show/song.m4a"), null, null), (file.Uri, file.Init, file.IndexRange));
    }

    [Fact]
    public void Periods_AreTimed_FromTheirStartsAndDurations_AndKeysKeepGrowingAcrossThem()
    {
        string set = """<AdaptationSet mimeType="video/mp4"><SegmentTemplate media="$Number$.m4s" duration="2"/><Representation id="v" bandwidth="1"/></AdaptationSet>""";
        var manifest = Parse(Mpd($"""
            <Period id="ad" duration="PT4S">{set}</Period>
            <Period id="show">{set}</Period>
            <Period id="credits" start="PT10S">{set}</Period>
            """, "type=\"static\" mediaPresentationDuration=\"PT14S\""));

        Assert.Equal([(0.0, 4.0), (4, 6), (10, 4)], manifest.Periods.Select(p => (p.Start.TotalSeconds, p.Duration!.Value.TotalSeconds)));
        var keys = Enumerable.Range(0, 3).SelectMany(p => Segments(manifest, period: p)).Select(s => s.Key).ToList();
        Assert.Equal(keys.Order(), keys);
        Assert.Equal(keys.Count, keys.Distinct().Count()); // Numbers start again in each period; keys don't.
        Assert.Equal(TimeSpan.FromSeconds(14), manifest.End);
    }

    [Fact]
    public void ADynamicManifest_GivesWhatLiveRecordingNeeds()
    {
        var manifest = Parse(Mpd("""
            <Location>https://live.example.test/channel/next.mpd</Location>
            <UTCTiming schemeIdUri="urn:mpeg:dash:utc:http-xsdate:2014" value="https://time.example.test/now"/>
            <Period id="0" start="PT0S"><AdaptationSet mimeType="video/mp4">
              <SegmentTemplate media="$Number$.m4s" duration="2" startNumber="0"/>
              <Representation id="v" bandwidth="1"/>
            </AdaptationSet></Period>
            """, """type="dynamic" availabilityStartTime="2026-12-07T10:00:00Z" minimumUpdatePeriod="PT2S" timeShiftBufferDepth="PT10S" suggestedPresentationDelay="PT6S" """));

        Assert.True(manifest.IsDynamic);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero), manifest.AvailabilityStartTime);
        Assert.Equal((TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(6)),
            (manifest.MinimumUpdatePeriod!.Value, manifest.TimeShiftBufferDepth!.Value, manifest.SuggestedPresentationDelay!.Value));
        Assert.Equal(new Uri("https://live.example.test/channel/next.mpd"), manifest.Location);
        Assert.Equal(new DashUtcTiming("urn:mpeg:dash:utc:http-xsdate:2014", "https://time.example.test/now"), Assert.Single(manifest.UtcTimings));
        Assert.Null(manifest.End);

        // 61 s in: pieces 0..29 have ended; the last 10 s (and one more) are still available.
        var segments = Segments(manifest, manifest.AvailabilityStartTime!.Value.AddSeconds(61));
        Assert.Equal(Enumerable.Range(24, 6).Select(n => $"{n}.m4s"), segments.Select(s => s.Uri.Segments[^1]));
        Assert.Equal(TimeSpan.FromSeconds(58), segments[^1].Start);
        Assert.Empty(Segments(manifest, manifest.AvailabilityStartTime!.Value.AddSeconds(1)));
    }

    [Fact]
    public void ALiveTimelineThatRepeatsToNow_EndsWithThePieceMadeLast()
    {
        var manifest = Parse(Mpd("""
            <Period start="PT10S"><AdaptationSet mimeType="video/mp4">
              <SegmentTemplate timescale="10" media="$Time$.m4s" presentationTimeOffset="1000">
                <SegmentTimeline><S t="1000" d="20" r="-1"/></SegmentTimeline>
              </SegmentTemplate>
              <Representation id="v" bandwidth="1"/>
            </AdaptationSet></Period>
            """, """type="dynamic" availabilityStartTime="2026-01-01T00:00:00Z" """));

        var segments = Segments(manifest, new DateTimeOffset(2026, 1, 1, 0, 0, 17, 500, TimeSpan.Zero));

        Assert.Equal(["1000.m4s", "1020.m4s", "1040.m4s"], segments.Select(s => s.Uri.Segments[^1])); // 7.5 s into the period.
        Assert.Equal(TimeSpan.FromSeconds(10), segments[0].Start);
    }

    [Theory]
    [InlineData("<MPD", null)]
    [InlineData("<NotMpd xmlns=\"urn:mpeg:dash:schema:mpd:2011\"/>", null)]
    [InlineData("<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" type=\"static\"/>", "no periods")]
    [InlineData("<MPD type=\"static\" mediaPresentationDuration=\"ten seconds\"><Period/></MPD>", "mediaPresentationDuration")]
    [InlineData("<MPD type=\"static\"><Period><AdaptationSet><SegmentTemplate duration=\"2\"/><Representation id=\"v\" bandwidth=\"1\"/></AdaptationSet></Period></MPD>", "no media pattern")]
    [InlineData("<MPD type=\"static\"><Period><AdaptationSet><Representation id=\"v\" bandwidth=\"1\"><SegmentBase indexRange=\"9-1\"/></Representation></AdaptationSet></Period></MPD>", "byte range")]
    [InlineData("<MPD type=\"static\"><Period><AdaptationSet><Representation id=\"v\" bandwidth=\"1\"><BaseURL>ftp://x/</BaseURL></Representation></AdaptationSet></Period></MPD>", "can't be used")]
    [InlineData("<MPD type=\"static\"><Period><AdaptationSet><SegmentTemplate timescale=\"0\" media=\"x\"/><Representation id=\"v\" bandwidth=\"1\"/></AdaptationSet></Period></MPD>", "timescale")]
    [InlineData("<MPD type=\"static\"><Period/><Period><AdaptationSet/></Period></MPD>", "period 2 starts")]
    public void AManifestThatCantBeRead_SaysWhy(string xml, string? problem)
    {
        var refused = Record.Exception(() => Parse(xml));

        if (problem is null)
        {
            Assert.IsType<ContentProtectedException>(refused); // Not a manifest at all (not even XML): the check can't tell, so it refuses.
            return;
        }

        Assert.StartsWith("The stream's manifest couldn't be read: ", Assert.IsType<DashManifestException>(refused).Message);
        Assert.Contains(problem, refused.Message);
    }

    [Fact]
    public void TimingProblems_ShowWhenThePiecesAreWorkedOut()
    {
        var noLength = Parse(Mpd("""<Period><AdaptationSet><SegmentTemplate media="$Number$.m4s" duration="2"/><Representation id="v" bandwidth="1"/></AdaptationSet></Period>""", "type=\"static\""));
        var noStart = Parse(Mpd("""<Period><AdaptationSet><SegmentTemplate media="$Number$.m4s" duration="2"/><Representation id="v" bandwidth="1"/></AdaptationSet></Period>""", "type=\"dynamic\""));
        var noTiming = Parse(Mpd("""<Period><AdaptationSet><SegmentTemplate media="$Number$.m4s"/><Representation id="v" bandwidth="1"/></AdaptationSet></Period>"""));
        var timeWithoutTimeline = Parse(Mpd("""<Period><AdaptationSet><SegmentList><SegmentURL media="a"/><SegmentURL media="b"/></SegmentList><Representation id="v" bandwidth="1"/></AdaptationSet></Period>"""));

        Assert.Contains("how many pieces", Assert.Throws<DashManifestException>(() => Segments(noLength)).Message);
        Assert.Contains("availabilityStartTime", Assert.Throws<DashManifestException>(() => Segments(noStart)).Message);
        Assert.Contains("neither how long", Assert.Throws<DashManifestException>(() => Segments(noTiming)).Message);
        Assert.Contains("how long its pieces are", Assert.Throws<DashManifestException>(() => Segments(timeWithoutTimeline)).Message);
    }

    [Fact]
    public void TrickModeAndImageSets_AreMarked_AndRolesAndLanguagesRead()
    {
        var manifest = Parse(Mpd("""
            <Period>
              <AdaptationSet mimeType="video/mp4"><Representation id="v" bandwidth="1"/></AdaptationSet>
              <AdaptationSet mimeType="video/mp4"><EssentialProperty schemeIdUri="http://dashif.org/guidelines/trickmode" value="1"/><Representation id="t" bandwidth="1"/></AdaptationSet>
              <AdaptationSet contentType="image" mimeType="image/jpeg"><Representation id="thumbs" bandwidth="1"/></AdaptationSet>
              <AdaptationSet lang="fr"><Role schemeIdUri="urn:mpeg:dash:role:2011" value="dub"/><Representation id="a" bandwidth="1" codecs="ec-3"><AudioChannelConfiguration schemeIdUri="urn:mpeg:mpegB:cicp:ChannelConfiguration" value="6"/></Representation></AdaptationSet>
              <AdaptationSet mimeType="application/mp4"><Representation id="subs" bandwidth="1" codecs="stpp"/></AdaptationSet>
            </Period>
            """));

        var sets = manifest.Periods[0].AdaptationSets;

        Assert.Equal([DashContentType.Video, DashContentType.Video, DashContentType.Image, DashContentType.Audio, DashContentType.Text], sets.Select(s => s.ContentType));
        Assert.Equal([false, true, false, false, false], sets.Select(s => s.IsTrickMode));
        Assert.Equal(("fr", "dub", 6), (sets[3].Language, Assert.Single(sets[3].Roles), sets[3].Representations[0].AudioChannels));
    }

    [Theory]
    [InlineData("widevine-playready.mpd")]
    [InlineData("clearkey.mpd")]
    [InlineData("default-kid-only.mpd")]
    [InlineData("protection-in-representation.mpd")]
    [InlineData("remote-period.mpd")]
    public void AProtectedManifest_IsRefusedBeforeAnythingIsRead(string sample)
    {
        var refused = Assert.Throws<ContentProtectedException>(() => Parse(Sample(sample)));

        Assert.False(refused.Check.IsAllowed);
    }

    [Theory]
    [InlineData("<ContentProtection schemeIdUri=\"urn:mpeg:dash:mp4protection:2011\" value=\"cenc\"/>")]
    [InlineData("<ContentProtection xmlns:cenc=\"urn:mpeg:cenc:2013\" schemeIdUri=\"urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed\"><cenc:pssh>AAAA</cenc:pssh></ContentProtection>")]
    public void ProtectionIsFoundFirst_EvenInAManifestThatCouldntBeReadOtherwise(string protection)
    {
        // The rest is broken (no periods, a bad duration, a template with no media): the check still comes first.
        string xml = $"<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" type=\"static\" mediaPresentationDuration=\"soon\"><Period><AdaptationSet>{protection}<SegmentTemplate/></AdaptationSet></Period></MPD>";

        var refused = Assert.Throws<ContentProtectedException>(() => Parse(xml));

        Assert.Equal(ContentProtectedException.ProtectedMessage, refused.Message);
    }

    [Fact]
    public void AKeyIdOnItsOwn_IsRefused()
    {
        string xml = Mpd("""<Period><AdaptationSet xmlns:cenc="urn:mpeg:cenc:2013" cenc:default_KID="10000000-1000-1000-1000-100000000001" mimeType="video/mp4"><Representation id="v" bandwidth="1"/></AdaptationSet></Period>""");

        Assert.Equal(ProtectionStatus.Protected, Assert.Throws<ContentProtectedException>(() => Parse(xml)).Check.Status);
    }

    [Fact]
    public void AByteOrderMark_IsAllowed()
    {
        var manifest = Parse((char)0xFEFF + Sample("clear.mpd"));

        Assert.Single(manifest.Periods);
    }
}
