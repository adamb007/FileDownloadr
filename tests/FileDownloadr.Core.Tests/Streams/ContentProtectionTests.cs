using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Tests.Infrastructure;
using static FileDownloadr.Core.Tests.Streams.Mp4;

namespace FileDownloadr.Core.Tests.Streams;

/// <summary>
/// The content-protection check (CLAUDE.md, rule 1). Every detection rule has a sample here, so the check can't quietly
/// stop catching it. Anything it can't be sure about must be refused too.
/// </summary>
public class ContentProtectionTests
{
    private static string Sample(string path) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Streams", "Samples", path));

    // HLS

    [Theory]
    [InlineData("clear-master.m3u8")]
    [InlineData("clear-media.m3u8")]
    [InlineData("aes128.m3u8")] // AES-128 with the key on the web, relative, and switched off again.
    [InlineData("aes128-identity.m3u8")] // KEYFORMAT="identity", key inline.
    public void Hls_ClearOrAes128_IsAllowed(string sample)
    {
        var check = ContentProtection.CheckHlsPlaylist(Sample("hls/" + sample));

        Assert.Equal(ProtectionCheck.Clear, check);
        ContentProtection.EnsureAllowed(check);
    }

    [Theory]
    [InlineData("fairplay.m3u8", "Line 5: #EXT-X-KEY uses KEYFORMAT \"com.apple.streamingkeydelivery\" (FairPlay).")]
    [InlineData("sample-aes.m3u8", "Line 4: #EXT-X-KEY uses METHOD=SAMPLE-AES.")]
    [InlineData("widevine-cmaf.m3u8", "(Widevine)")]
    [InlineData("playready.m3u8", "KEYFORMAT \"com.microsoft.playready\" (PlayReady)")]
    [InlineData("aes128-widevine-keyformat.m3u8", "(Widevine)")] // AES-128, but with a DRM key format.
    [InlineData("aes128-skd-uri.m3u8", "#EXT-X-KEY gets its key from \"skd://twelve\" (FairPlay).")]
    [InlineData("session-key-fairplay.m3u8", "Line 3: #EXT-X-SESSION-KEY uses KEYFORMAT")]
    [InlineData("session-key-widevine.m3u8", "#EXT-X-SESSION-KEY")]
    [InlineData("key-changes-later.m3u8", "Line 9:")] // Clear at first, protected from a later segment.
    [InlineData("adobe-access.m3u8", "Adobe Access")]
    public void Hls_Protected_IsRefused(string sample, string reason)
    {
        var check = ContentProtection.CheckHlsPlaylist(Sample("hls/" + sample));

        Assert.Equal(ProtectionStatus.Protected, check.Status);
        Assert.Contains(reason, check.Reason);
        var refused = Assert.Throws<ContentProtectedException>(() => ContentProtection.EnsureAllowed(check));
        Assert.Equal("This stream is DRM-protected and can't be downloaded.", refused.Message);
        Assert.Same(check, refused.Check);
    }

    [Theory]
    [InlineData("#EXT-X-KEY:METHOD=SAMPLE-AES-CTR,URI=\"https://example.com/k\"")]
    [InlineData("#EXT-X-KEY:METHOD=SAMPLE-AES-CENC,URI=\"https://example.com/k\"")]
    [InlineData("#EXT-X-KEY:METHOD=ISO-23001-7,URI=\"https://example.com/k\"")]
    [InlineData("#ext-x-key:METHOD=SAMPLE-AES,URI=\"https://example.com/k\"")] // Tags in another case still count.
    [InlineData("#EXT-X-KEY :METHOD=SAMPLE-AES,URI=\"https://example.com/k\"")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\",keyformat=\"com.apple.streamingkeydelivery\"")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\",KEYFORMAT=\"Identity\"")] // Only exactly "identity".
    [InlineData("#EXT-X-KEY:METHOD=NONE,KEYFORMAT=\"com.widevine\"")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"SKD://key\"")]
    public void Hls_OtherProtectedKeys_AreRefused(string key)
    {
        var check = ContentProtection.CheckHlsPlaylist(MediaPlaylist(key));

        Assert.Equal(ProtectionStatus.Protected, check.Status);
    }

    [Theory]
    [InlineData("#EXT-X-KEY:URI=\"k.bin\"", "has no METHOD")]
    [InlineData("#EXT-X-KEY:", "has no METHOD")]
    [InlineData("#EXT-X-KEY", "has no METHOD")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128", "no key URI")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"\"", "no key URI")]
    [InlineData("#EXT-X-KEY:METHOD=AES-256,URI=\"k.bin\"", "METHOD \"AES-256\"")]
    [InlineData("#EXT-X-KEY:METHOD=aes-128,URI=\"k.bin\"", "METHOD \"aes-128\"")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin", "couldn't be read")] // Unclosed quote.
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\"x,IV=0x1", "couldn't be read")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,METHOD=SAMPLE-AES,URI=\"k.bin\"", "couldn't be read")] // Repeated.
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\",method=NONE", "couldn't be read")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\",junk", "couldn't be read")]
    [InlineData("#EXT-X-KEY:METHOD=AES-128,URI=\"ftp://example.com/k.bin\"", "unexpected place (\"ftp:\")")]
    [InlineData("#EXT-X-SESSION-KEY:METHOD=NONE", "METHOD \"NONE\"")] // Not valid for a session key.
    public void Hls_KeysThatCantBeRead_AreRefusedAsUncertain(string key, string reason)
    {
        var check = ContentProtection.CheckHlsPlaylist(MediaPlaylist(key));

        Assert.Equal(ProtectionStatus.Uncertain, check.Status);
        Assert.Contains(reason, check.Reason);
        var refused = Assert.Throws<ContentProtectedException>(() => ContentProtection.EnsureAllowed(check));
        Assert.Equal("This stream may be DRM-protected, so it can't be downloaded.", refused.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html><body>Not found</body></html>")]
    [InlineData("#EXTINF:6.0,\nsegment0.ts")]
    public void Hls_SomethingThatIsntAPlaylist_IsUncertain(string text)
    {
        var check = ContentProtection.CheckHlsPlaylist(text);

        Assert.Equal(ProtectionStatus.Uncertain, check.Status);
        Assert.Equal("This isn't an HLS playlist.", check.Reason);
    }

    [Fact]
    public void Hls_WindowsLineEndings_AByteOrderMark_AndQuotedCommas_AreRead()
    {
        string playlist = "﻿#EXTM3U\r\n#EXT-X-KEY:METHOD=AES-128,URI=\"https://example.com/k?a=1,b=2\",IV=0x01\r\n"
            + "#EXTINF:6,\r\nsegment0.ts\r\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"https://example.com/k?a=1,b=2\"\r\n";

        var check = ContentProtection.CheckHlsPlaylist(playlist);

        Assert.Equal(ProtectionStatus.Protected, check.Status);
        Assert.StartsWith("Line 5:", check.Reason);
    }

    // DASH

    [Fact]
    public void Dash_Clear_IsAllowed()
    {
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckDashManifest(Sample("dash/clear.mpd")));
    }

    [Theory]
    [InlineData("widevine-playready.mpd", "ContentProtection element (Common Encryption)")]
    [InlineData("clearkey.mpd", "ContentProtection element (ClearKey)")]
    [InlineData("protection-in-representation.mpd", "(PlayReady)")] // Only one quality is protected: still refused.
    [InlineData("default-kid-only.mpd", "default_KID")]
    public void Dash_Protected_IsRefused(string sample, string reason)
    {
        var check = ContentProtection.CheckDashManifest(Sample("dash/" + sample));

        Assert.Equal(ProtectionStatus.Protected, check.Status);
        Assert.Contains(reason, check.Reason);
        Assert.Throws<ContentProtectedException>(() => ContentProtection.EnsureAllowed(check));
    }

    [Theory]
    [InlineData("<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\"><Period><contentprotection /></Period></MPD>")]
    [InlineData("<MPD><Period><AdaptationSet><ContentProtection xmlns=\"urn:other\" /></AdaptationSet></Period></MPD>")]
    [InlineData("<MPD xmlns:cenc=\"urn:mpeg:cenc:2013\"><Period><cenc:pssh>AAAA</cenc:pssh></Period></MPD>")]
    public void Dash_ProtectionInAnyCaseOrNamespace_IsRefused(string manifest)
    {
        Assert.Equal(ProtectionStatus.Protected, ContentProtection.CheckDashManifest(manifest).Status);
    }

    [Theory]
    [InlineData("<MPD><Period>", "couldn't be read")]
    [InlineData("not xml", "couldn't be read")]
    [InlineData("", "couldn't be read")]
    [InlineData("<html><body>Sign in</body></html>", "This isn't a DASH manifest.")]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE MPD [<!ENTITY cp \"ContentProtection\">]><MPD><Period /></MPD>", "couldn't be read")]
    public void Dash_SomethingThatCantBeRead_IsUncertain(string manifest, string reason)
    {
        var check = ContentProtection.CheckDashManifest(manifest);

        Assert.Equal(ProtectionStatus.Uncertain, check.Status);
        Assert.Contains(reason, check.Reason);
    }

    [Fact]
    public void Dash_PartsLoadedFromElsewhere_AreUncertain()
    {
        var check = ContentProtection.CheckDashManifest(Sample("dash/remote-period.mpd"));

        Assert.Equal(ProtectionStatus.Uncertain, check.Status);
        Assert.Contains("xlink", check.Reason);
    }

    // MP4 / CMAF segments

    [Fact]
    public void Mp4_ClearInitAndMediaSegments_AreAllowed()
    {
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(ClearInit()));

        // The media itself isn't searched, so bytes there that happen to look like a protection box don't count.
        byte[] media = [.. TestData.RandomBytes(500), .. Pssh(Widevine), .. TestData.RandomBytes(500)];
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(MediaSegment(media)));
    }

    [Fact]
    public void Mp4_ALargeBoxOrOneRunningToTheEnd_IsRead()
    {
        byte[] toTheEnd = Box("mdat", TestData.RandomBytes(100));
        toTheEnd[0] = toTheEnd[1] = toTheEnd[2] = toTheEnd[3] = 0; // Size 0: runs to the end.

        Assert.True(ContentProtection.CheckSegment([.. Styp(), .. LargeBox("mdat", TestData.RandomBytes(100))]).IsAllowed);
        Assert.True(ContentProtection.CheckSegment([.. Styp(), .. toTheEnd]).IsAllowed);
        Assert.Equal(ProtectionStatus.Protected,
            ContentProtection.CheckSegment([.. Ftyp(), .. LargeBox("moov", Track(VideoEntry("encv", Sinf("avc1"))))]).Status);
    }

    [Fact]
    public void Mp4_AFullyEncryptedInitSegment_IsRefused()
    {
        byte[] init = Init(
            Track(VideoEntry("encv", Sinf("avc1"))),
            Track(AudioEntry("enca", Sinf("mp4a"))),
            Pssh(Widevine),
            Pssh(PlayReady));

        var check = ContentProtection.CheckSegment(init);

        Assert.Equal(ProtectionStatus.Protected, check.Status);
        var refused = Assert.Throws<ContentProtectedException>(() => ContentProtection.EnsureAllowed(check));
        Assert.Equal("This stream is DRM-protected and can't be downloaded.", refused.Message);
    }

    /// <summary>Each protection box on its own, in a segment that is otherwise clear.</summary>
    public static TheoryData<string, byte[]> EachProtectionBox => new()
    {
        { "pssh", Init(Track(VideoEntry("avc1")), Pssh(Widevine)) },
        { "pssh", MediaSegment(TestData.RandomBytes(100), Pssh(PlayReady)) }, // Key rotation: in a fragment.
        { "pssh", [.. MediaSegment(TestData.RandomBytes(100)), .. Pssh(Widevine)] }, // At the top level.
        { "tenc", Init(Track(VideoEntry("avc1", Box("abcd", Box("wxyz", Tenc()))))) }, // Even inside unknown boxes.
        { "sinf", Init(Track(VideoEntry("avc1", Sinf("avc1")))) },
        { "encv", Init(Track(VideoEntry("encv"))) },
        { "enca", Init(Track(AudioEntry("enca"))) },
        { "enct", Init(Track(Box("enct", new byte[16]))) },
        { "encs", Init(Track(Box("encs", new byte[16]))) },
        { "senc", MediaSegment(TestData.RandomBytes(100), FullBox("senc", [0, 0, 0, 1], new byte[8])) },
        { "pssh (PIFF)", [.. Init(Track(VideoEntry("avc1"))), .. Uuid(new Guid("d08a4f18-10f3-4a82-b6c8-32d8aba183d3"), new byte[24])] },
        { "tenc (PIFF)", Init(Track(VideoEntry("avc1"), Uuid(new Guid("8974dbce-7be7-4c51-84f9-7148f9882554"), new byte[24]))) },
        { "senc (PIFF)", MediaSegment(TestData.RandomBytes(100), Uuid(new Guid("a2394f52-5a9b-4f14-a244-6c427c648df4"), new byte[12])) },
    };

    [Theory]
    [MemberData(nameof(EachProtectionBox))]
    public void Mp4_EachProtectionBox_IsRefused(string box, byte[] segment)
    {
        var check = ContentProtection.CheckSegment(segment);

        Assert.Equal(ProtectionStatus.Protected, check.Status);
        Assert.Equal($"The segment has an MP4 \"{box}\" box, which only encrypted content has.", check.Reason);
    }

    [Fact]
    public void Mp4_OtherUuidBoxes_AreAllowed()
    {
        Assert.True(ContentProtection.CheckSegment(Init(Track(VideoEntry("avc1"), Uuid(Guid.NewGuid(), new byte[24])))).IsAllowed);
    }

    [Fact]
    public void Mp4_ACutShortOrDamagedSegment_IsUncertain()
    {
        byte[] init = ClearInit();
        byte[] tooBig = [.. init];
        tooBig[0x20] = 0x7F; // The moov box claims to be far longer than the segment.

        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(init.AsSpan(0, init.Length - 10)).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(init.AsSpan(0, 5)).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(tooBig).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment([.. init, 0, 0, 0, 4, 0x41, 0x42, 0x43, 0x44]).Status);
    }

    [Fact]
    public void Segments_InAnUnknownFormat_AreUncertain()
    {
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment([]).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment("<html>Not found</html>"u8).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(new byte[1000]).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment([0x80, .. TestData.RandomBytes(999)]).Status);
    }

    // Text subtitles

    private static byte[] SampleBytes(string path) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Streams", "Samples", path));

    [Theory]
    [InlineData("subtitles/clear.vtt")]
    [InlineData("subtitles/imsc.ttml")]
    public void TextSubtitles_AreClear(string sample)
    {
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(SampleBytes(sample)));
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment([0xEF, 0xBB, 0xBF, .. SampleBytes(sample)])); // With a byte order mark.
    }

    [Fact]
    public void AnEmptyWebVttFile_IsClear()
    {
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment("WEBVTT"u8));
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment("WEBVTT - empty\r\n"u8));
    }

    [Theory]
    [InlineData("subtitles/not-webvtt.vtt")]
    [InlineData("subtitles/not-ttml.xml")]
    [InlineData("subtitles/damaged.ttml")]
    public void TextThatOnlyLooksLikeSubtitles_IsUncertain(string sample) =>
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(SampleBytes(sample)).Status);

    [Fact]
    public void TtmlWithADocumentTypeDefinition_IsUncertain() =>
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(
            """<?xml version="1.0"?><!DOCTYPE tt [<!ENTITY a "aaaa">]><tt xmlns="http://www.w3.org/ns/ttml"><body/></tt>"""u8).Status);

    [Fact]
    public void EncryptedSubtitlesInMp4_AreProtected()
    {
        // WebVTT in fragmented MP4 is encrypted as "enct" with a protection scheme box, like any other track.
        var check = ContentProtection.CheckSegment(Init(Track(VideoEntry("enct", Sinf("wvtt")))));
        Assert.Equal(ProtectionStatus.Protected, check.Status);
    }

    // MPEG-TS segments

    [Fact]
    public void Ts_Clear_IsAllowed()
    {
        byte[] segment = Ts.Segment(Ts.Pat(), Ts.ClearPmt(), Ts.Media(Ts.VideoPid), Ts.Media(Ts.AudioPid), Ts.Media(Ts.VideoPid));

        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(segment));
    }

    [Theory]
    [InlineData(0xDB, "type 0xDB")] // H.264 with SAMPLE-AES
    [InlineData(0xCF, "type 0xCF")] // AAC
    [InlineData(0xC1, "type 0xC1")] // AC-3
    [InlineData(0xC2, "type 0xC2")] // E-AC-3
    public void Ts_SampleAesStreams_AreRefused(byte streamType, string reason)
    {
        byte[] segment = Ts.Segment(Ts.Pat(), Ts.Pmt([], (0x1B, Ts.VideoPid, []), (streamType, Ts.AudioPid, [])), Ts.Media(Ts.VideoPid));

        var check = ContentProtection.CheckSegment(segment);

        Assert.Equal(ProtectionStatus.Protected, check.Status);
        Assert.Contains(reason, check.Reason);
    }

    [Fact]
    public void Ts_ScrambledPacketsOrConditionalAccess_AreRefused()
    {
        byte[] scrambled = Ts.Segment(Ts.Pat(), Ts.ClearPmt(), Ts.Media(Ts.VideoPid), Ts.Media(Ts.VideoPid, scrambling: 2));
        byte[] programCa = Ts.Segment(Ts.Pat(), Ts.Pmt([0x09, 4, 0x0B, 0x00, 0xE1, 0x23], (0x1B, Ts.VideoPid, [])));
        byte[] streamCa = Ts.Segment(Ts.Pat(), Ts.Pmt([], (0x1B, Ts.VideoPid, [0x0A, 4, 0x65, 0x6E, 0x67, 0x00, 0x09, 4, 0x0B, 0x00, 0xE1, 0x23])));

        Assert.Equal("The MPEG-TS packets are scrambled.", ContentProtection.CheckSegment(scrambled).Reason);
        Assert.Equal(ProtectionStatus.Protected, ContentProtection.CheckSegment(programCa).Status);
        Assert.Contains("conditional access", ContentProtection.CheckSegment(streamCa).Reason);
    }

    [Fact]
    public void Ts_ACutShortOrDamagedSegment_IsUncertain()
    {
        byte[] segment = Ts.Segment(Ts.Pat(), Ts.ClearPmt(), Ts.Media(Ts.VideoPid));
        byte[] outOfStep = [.. segment];
        outOfStep[188 * 2] = 0x48;

        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(segment.AsSpan(0, segment.Length - 1)).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(outOfStep).Status);
        Assert.Contains("no stream table", ContentProtection.CheckSegment(Ts.Segment(Ts.Media(Ts.VideoPid), Ts.Media(Ts.VideoPid))).Reason);
    }

    // WebM segments

    [Fact]
    public void WebM_Clear_IsAllowed()
    {
        byte[] compressed = WebM.Element(WebM.ContentEncodings,
            WebM.Element(WebM.ContentEncoding, WebM.Uint(WebM.ContentEncodingType, 0), WebM.Element(WebM.ContentCompression)));

        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(WebM.File(WebM.Track(1, "V_VP9"), WebM.Track(2, "A_OPUS"))));
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(WebM.File(WebM.Track(1, "V_VP9", compressed))));
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(WebM.Cluster1())); // A media segment.

        byte[] live = [.. WebM.Header(), .. WebM.UnknownSize(WebM.Segment,
            WebM.Element(WebM.Tracks, WebM.Track(1, "V_VP8")), WebM.UnknownSize(WebM.Cluster, WebM.Uint(WebM.Timecode, 0)))];
        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(live));
    }

    [Fact]
    public void WebM_EncryptedTracks_AreRefused()
    {
        byte[] encrypted = WebM.File(WebM.Track(1, "V_VP9", WebM.EncryptedEncoding()), WebM.Track(2, "A_OPUS"));
        byte[] typeOnly = WebM.File(WebM.Track(1, "V_VP9", WebM.Element(WebM.ContentEncodings,
            WebM.Element(WebM.ContentEncoding, WebM.Uint(WebM.ContentEncodingType, 1)))));
        byte[] live = [.. WebM.Header(), .. WebM.UnknownSize(WebM.Segment,
            WebM.Element(WebM.Tracks, WebM.Track(1, "V_VP9", WebM.EncryptedEncoding())))];

        var check = ContentProtection.CheckSegment(encrypted);
        Assert.Equal(ProtectionStatus.Protected, check.Status);
        Assert.Equal("A WebM track is encrypted (ContentEncodingType 1).", check.Reason);
        Assert.Equal(ProtectionStatus.Protected, ContentProtection.CheckSegment(typeOnly).Status);
        Assert.Equal(ProtectionStatus.Protected, ContentProtection.CheckSegment(live).Status);
    }

    [Fact]
    public void WebM_TheInitBytesOfAWholeFile_AreChecked_ThoughTheSegmentCarriesOnPastThem()
    {
        // DASH on-demand WebM: the init segment is the file's start, cut off before the clusters.
        static byte[] InitOf(params byte[][] tracks)
        {
            byte[] info = WebM.Element(WebM.Info, WebM.Uint(WebM.TimecodeScale, 1));
            byte[] tracksElement = WebM.Element(WebM.Tracks, tracks);
            byte[] file = [.. WebM.Header(), .. WebM.Element(WebM.Segment, info, tracksElement, WebM.Cluster1(), WebM.Cluster1())];
            return file[..(WebM.Header().Length + 12 + info.Length + tracksElement.Length)];
        }

        byte[] clear = InitOf(WebM.Track(1, "V_VP9"), WebM.Track(2, "A_OPUS"));
        byte[] encrypted = InitOf(WebM.Track(1, "V_VP9", WebM.EncryptedEncoding()));

        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(clear));
        Assert.Equal(ProtectionStatus.Protected, ContentProtection.CheckSegment(encrypted).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(clear.AsSpan(0, clear.Length - 5)).Status); // The tracks cut short.
    }

    [Fact]
    public void WebM_ContentEncryption_IsRefusedWhateverTheEncodingType()
    {
        byte[] encryptionOnly = WebM.File(WebM.Track(1, "V_VP9", WebM.Element(WebM.ContentEncodings,
            WebM.Element(WebM.ContentEncoding, WebM.Element(WebM.ContentEncryption, WebM.Uint(WebM.ContentEncAlgo, 5))))));

        Assert.Equal("A WebM track is encrypted (ContentEncryption).", ContentProtection.CheckSegment(encryptionOnly).Reason);
    }

    [Fact]
    public void WebM_ACutShortOrDamagedSegment_IsUncertain()
    {
        byte[] file = WebM.File(WebM.Track(1, "V_VP9"));
        byte[] badSize = [.. WebM.Header(), .. WebM.Element(WebM.Tracks, WebM.Track(1, "V_VP9"))];
        badSize[WebM.Header().Length + 4] = 0x00; // A size with no length marker.
        byte[] unknownTrackSize = [.. WebM.Header(), .. WebM.UnknownSize(WebM.Tracks, WebM.Track(1, "V_VP9"))];

        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(file.AsSpan(0, file.Length - 3)).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(badSize).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(unknownTrackSize).Status);
    }

    [Fact]
    public void WebM_TheStartOfAFile_IsCheckedAsFarAsItGoes_ButNeverPartOfAnElementInside()
    {
        // A DASH on-demand file's init range: the header and tracks of a segment whose clusters come later.
        byte[] Start(params byte[][] tracks)
        {
            byte[] whole = WebM.File(tracks);
            return whole.AsSpan(0, whole.Length - WebM.Cluster1().Length).ToArray();
        }

        Assert.Equal(ProtectionCheck.Clear, ContentProtection.CheckSegment(Start(WebM.Track(1, "V_VP9"), WebM.Track(2, "A_OPUS"))));
        Assert.Equal(ProtectionStatus.Protected,
            ContentProtection.CheckSegment(Start(WebM.Track(1, "V_VP9", WebM.EncryptedEncoding()))).Status);

        byte[] cutInTracks = Start(WebM.Track(1, "V_VP9"), WebM.Track(2, "A_OPUS"));
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(cutInTracks.AsSpan(0, cutInTracks.Length - 4)).Status);

        // Only the segment itself: a cluster or the tracks given in part are still uncertain.
        byte[] tracks = WebM.Element(WebM.Tracks, WebM.Track(1, "V_VP9"));
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment([.. WebM.Header(), .. tracks.AsSpan(0, tracks.Length - 2)]).Status);
        byte[] cluster = WebM.Cluster1();
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(cluster.AsSpan(0, cluster.Length - 5)).Status);
    }

    // Packed audio (HLS audio-only segments)

    [Fact]
    public void PackedAudio_IsAllowed_AndAnythingElseAfterAnId3Tag_IsUncertain()
    {
        byte[] id3 = [.. "ID3"u8, 4, 0, 0, 0, 0, 0, 5, 1, 2, 3, 4, 5];
        byte[] adts = [0xFF, 0xF1, 0x50, 0x80, 0x02, 0x1F, 0xFC, .. TestData.RandomBytes(10)];

        Assert.True(ContentProtection.CheckSegment([.. id3, .. adts]).IsAllowed);
        Assert.True(ContentProtection.CheckSegment([0xFF, 0xFB, 0x90, 0x64, .. TestData.RandomBytes(10)]).IsAllowed); // MP3
        Assert.True(ContentProtection.CheckSegment([0x0B, 0x77, .. TestData.RandomBytes(10)]).IsAllowed); // AC-3
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment([.. id3, .. ClearInit()]).Status);
        Assert.Equal(ProtectionStatus.Uncertain, ContentProtection.CheckSegment(id3.AsSpan(0, 12)).Status);
    }

    [Fact]
    public void Refusals_AreFinal_NotRetried()
    {
        var refused = new ContentProtectedException(ProtectionCheck.Clear with { Status = ProtectionStatus.Protected });

        Assert.IsAssignableFrom<DownloadException>(refused);
        Assert.False(refused.IsTransient);
    }

    private static string MediaPlaylist(string key) =>
        $"#EXTM3U\n#EXT-X-VERSION:5\n#EXT-X-TARGETDURATION:6\n{key}\n#EXTINF:6.0,\nsegment0.ts\n#EXT-X-ENDLIST\n";
}
