using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;

namespace FileDownloadr.Core.Tests.Streams.Hls;

public class HlsPlaylistTests
{
    private static readonly Uri Base = new("https://cdn.example.com/show/master.m3u8?token=abc");

    private static string Sample(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Streams", "Samples", "hls", name));

    [Fact]
    public void AMasterPlaylist_ListsItsQualitiesAndTracks()
    {
        var master = Assert.IsType<HlsMasterPlaylist>(HlsPlaylist.Parse(Sample("clear-master.m3u8"), Base));

        Assert.Equal(2, master.Variants.Count);
        var hd = master.Variants[0];
        Assert.Equal(new Uri("https://cdn.example.com/show/1080p/index.m3u8"), hd.Uri);
        Assert.Equal(5_000_000, hd.Bandwidth);
        Assert.Equal(4_500_000, hd.AverageBandwidth);
        Assert.Equal("1920×1080", hd.Resolution);
        Assert.Equal(["avc1.640028", "mp4a.40.2"], hd.Codecs);
        Assert.Equal("aac", hd.AudioGroup);
        Assert.Equal("subs", hd.SubtitlesGroup);
        Assert.True(hd.HasVideo);
        Assert.Null(master.Variants[1].AverageBandwidth);

        var audio = Assert.Single(master.Group(HlsRenditionType.Audio, "aac"));
        Assert.Equal(new HlsRendition
        {
            Type = HlsRenditionType.Audio,
            GroupId = "aac",
            Name = "English",
            Language = "en",
            IsDefault = true,
            AutoSelect = true,
            Uri = new Uri("https://cdn.example.com/show/audio/en.m3u8"),
        }, audio);
        Assert.Equal("subs", Assert.Single(master.Group(HlsRenditionType.Subtitles, "subs")).GroupId);
        Assert.Empty(master.Group(HlsRenditionType.Audio, null));
    }

    [Fact]
    public void AMediaPlaylist_ListsItsSegments()
    {
        var media = Assert.IsType<HlsMediaPlaylist>(HlsPlaylist.Parse(Sample("clear-media.m3u8"), Base));

        Assert.Equal(TimeSpan.FromSeconds(6), media.TargetDuration);
        Assert.Equal(HlsPlaylistType.Vod, media.Type);
        Assert.True(media.HasEnded);
        Assert.False(media.IsLive);
        Assert.Equal(TimeSpan.FromSeconds(16.5), media.Duration);
        Assert.Equal(["segment0.ts", "segment1.ts", "segment2.ts"], media.Segments.Select(s => s.Uri.Segments[^1]));
        Assert.Equal([0L, 1, 2], media.Segments.Select(s => s.SequenceNumber));
        Assert.All(media.Segments, s => Assert.Null(s.Key));
        Assert.Equal(new Uri("https://cdn.example.com/show/segment0.ts"), media.Segments[0].Uri);
    }

    [Fact]
    public void Aes128Keys_ApplyUntilTheNextKey_WithTheSequenceNumberAsTheUsualIv()
    {
        var media = Assert.IsType<HlsMediaPlaylist>(HlsPlaylist.Parse(Sample("aes128.m3u8"), Base));

        Assert.Equal(120, media.MediaSequence);
        var (first, second, third) = (media.Segments[0], media.Segments[1], media.Segments[2]);
        Assert.Equal(new Uri("https://example.com/keys/key120.bin"), first.Key!.Uri);
        Assert.Equal(Convert.FromHexString("00000000000000000000000000000078"), first.Key.IvFor(first.SequenceNumber));
        Assert.Equal(new Uri("https://cdn.example.com/show/key121.bin"), second.Key!.Uri);
        Assert.Null(second.Key.Iv);
        Assert.Equal(Convert.FromHexString("00000000000000000000000000000079"), second.Key.IvFor(second.SequenceNumber));
        Assert.Null(third.Key); // METHOD=NONE switches it off.
    }

    [Fact]
    public void InlineKeys_AreKept()
    {
        var media = Assert.IsType<HlsMediaPlaylist>(HlsPlaylist.Parse(Sample("aes128-identity.m3u8"), Base));

        var key = media.Segments[0].Key!;
        Assert.Equal("data", key.Uri.Scheme);
        Assert.EndsWith("base64,AAECAwQFBgcICQoLDA0ODw==", key.Uri.OriginalString);
    }

    [Theory]
    [InlineData("fairplay.m3u8")]
    [InlineData("widevine-cmaf.m3u8")]
    [InlineData("session-key-fairplay.m3u8")]
    [InlineData("key-changes-later.m3u8")]
    public void AProtectedPlaylist_IsRefusedBeforeAnythingIsRead(string sample)
    {
        var refused = Assert.Throws<ContentProtectedException>(() => HlsPlaylist.Parse(Sample(sample), Base));

        Assert.Equal(ContentProtectedException.ProtectedMessage, refused.Message);
    }

    [Fact]
    public void FragmentedMp4_ByteRanges_AndDiscontinuities_AreRead()
    {
        const string playlist = """
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-TARGETDURATION:4
            #EXT-X-MEDIA-SEQUENCE:7
            #EXT-X-MAP:URI="main.mp4",BYTERANGE="720@0"
            #EXTINF:4.004,Opening
            #EXT-X-BYTERANGE:50000@720
            main.mp4
            #EXTINF:4.004,
            #EXT-X-BYTERANGE:42000
            main.mp4
            #EXT-X-DISCONTINUITY
            #EXT-X-MAP:URI="advert/init.mp4"
            #EXTINF:2,
            advert/0.m4s
            #EXT-X-GAP
            #EXTINF:2,
            advert/1.m4s
            #EXT-X-ENDLIST
            """;

        var media = Assert.IsType<HlsMediaPlaylist>(HlsPlaylist.Parse(playlist, Base));

        Assert.Equal([7L, 8, 9, 10], media.Segments.Select(s => s.SequenceNumber));
        Assert.Equal(new HlsInitSection(new Uri("https://cdn.example.com/show/main.mp4"), new StreamByteRange(0, 720)), media.Segments[0].InitSection);
        Assert.Equal(new StreamByteRange(720, 50000), media.Segments[0].ByteRange);
        Assert.Equal(new StreamByteRange(50720, 42000), media.Segments[1].ByteRange); // Carries on from the last one.
        Assert.Equal(TimeSpan.FromSeconds(4.004), media.Segments[1].Duration);
        Assert.False(media.Segments[1].Discontinuity);
        Assert.True(media.Segments[2].Discontinuity);
        Assert.Equal(new HlsInitSection(new Uri("https://cdn.example.com/show/advert/init.mp4"), null), media.Segments[2].InitSection);
        Assert.Null(media.Segments[2].ByteRange);
        Assert.False(media.Segments[2].IsGap);
        Assert.True(media.Segments[3].IsGap);
        Assert.False(media.Segments[3].Discontinuity);
    }

    [Fact]
    public void ALivePlaylist_IsMarkedLive()
    {
        var media = Assert.IsType<HlsMediaPlaylist>(HlsPlaylist.Parse(
            "#EXTM3U\r\n#EXT-X-TARGETDURATION:2\r\n#EXT-X-MEDIA-SEQUENCE:5001\r\n#EXTINF:2.0,\r\nlive5001.ts\r\n", Base));

        Assert.True(media.IsLive);
        Assert.Null(media.Type);
        Assert.Equal(5001, Assert.Single(media.Segments).SequenceNumber);
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-VERSION:3\n", "it has no streams")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\na.m3u8\n#EXTINF:6,\nb.ts\n", "it mixes qualities and segments")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n", "line 2, a quality has no link")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n#EXT-X-STREAM-INF:BANDWIDTH=2\nb.m3u8\n", "line 2, a quality has no link")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=lots\na.m3u8\n", "line 2, \"lots\" isn't a whole number")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=wide\na.m3u8\n", "the resolution \"wide\" can't be read")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS=\"avc1\na.m3u8\n", "#EXT-X-STREAM-INF can't be read")]
    [InlineData("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,NAME=\"x\"\n#EXT-X-STREAM-INF:BANDWIDTH=1\na.m3u8\n", "a track has no group")]
    [InlineData("#EXTM3U\n#EXT-X-MEDIA:TYPE=MUSIC,GROUP-ID=\"a\",NAME=\"x\"\n#EXT-X-STREAM-INF:BANDWIDTH=1\na.m3u8\n", "unknown type \"MUSIC\"")]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nftp://example.com/a.m3u8\n", "the link \"ftp://example.com/a.m3u8\" can't be used")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\nsegment0.ts\n", "line 3, a segment has no duration")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n", "the last segment has no link")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:long,\na.ts\n", "\"long\" isn't a number")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n#EXT-X-BYTERANGE:100\na.ts\n", "a segment's byte range has no start")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\n#EXT-X-BYTERANGE:0@0\na.ts\n", "a byte range is empty")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\",IV=0xZZ\n#EXTINF:6,\na.ts\n", "IV isn't a 128-bit")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\",IV=12\n#EXTINF:6,\na.ts\n", "IV isn't a 128-bit")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"data:,x\",IV=0x01\n#EXTINF:6,\n#EXT-X-MAP:URI=\"data:,x\"\na.ts\n", "the link \"data:,x\" can't be used")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\"\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:6,\na.ts\n", "the init segment is encrypted but its key has no IV")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-PLAYLIST-TYPE:LIVE\n", "the playlist type \"LIVE\" is unknown")]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\na.ts\n#EXT-X-MEDIA-SEQUENCE:4\n", "comes after a segment")]
    [InlineData("#EXTM3U\n#EXT-X-DEFINE:NAME=\"host\",VALUE=\"x\"\n#EXT-X-TARGETDURATION:6\n", "variables")]
    [InlineData("#EXTM3U\n#EXT-X-I-FRAMES-ONLY\n#EXT-X-TARGETDURATION:6\n", "key frames")]
    public void APlaylistThatCantBeRead_SaysWhy(string playlist, string problem)
    {
        var error = Assert.Throws<HlsPlaylistException>(() => HlsPlaylist.Parse(playlist, Base));

        Assert.StartsWith("The stream's playlist couldn't be read: ", error.Message);
        Assert.Contains(problem, error.Message);
        Assert.False(error.IsTransient);
    }

    [Fact]
    public void ShortIvs_ArePaddedOnTheLeft()
    {
        var media = Assert.IsType<HlsMediaPlaylist>(HlsPlaylist.Parse(
            "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-KEY:METHOD=AES-128,URI=\"k\",IV=0X1F\n#EXTINF:6,\na.ts\n", Base));

        Assert.Equal(Convert.FromHexString("0000000000000000000000000000001F"), media.Segments[0].Key!.Iv);
    }
}
