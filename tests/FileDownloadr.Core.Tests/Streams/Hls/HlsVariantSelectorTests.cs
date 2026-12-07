using System.Security.Cryptography;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Tests.Infrastructure;

namespace FileDownloadr.Core.Tests.Streams.Hls;

public class HlsVariantSelectorTests
{
    private static readonly Uri Base = new("https://cdn.example.com/master.m3u8");

    private static HlsMasterPlaylist Master(string body) =>
        Assert.IsType<HlsMasterPlaylist>(HlsPlaylist.Parse("#EXTM3U\n" + body, Base));

    private static string Names(IEnumerable<HlsVariant> variants) =>
        string.Join(" ", variants.Select(v => v.Uri.Segments[^1].Replace(".m3u8", "", StringComparison.Ordinal)));

    [Fact]
    public void TheBestPictureComesFirst_ThenTheHighestFrameRate_ThenTheHighestBandwidth()
    {
        var master = Master("""
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2"
            360p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,FRAME-RATE=29.970,CODECS="avc1.640028,mp4a.40.2"
            1080p30.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=7500000,RESOLUTION=1920x1080,FRAME-RATE=59.940,CODECS="avc1.640032,mp4a.40.2"
            1080p60.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=8000000,RESOLUTION=1920x1080,FRAME-RATE=30.000,CODECS="avc1.640028,mp4a.40.2"
            1080p30-high.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=64000,CODECS="mp4a.40.5"
            audio-only.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1280x720,CODECS="avc1.64001f,mp4a.40.2"
            720p.m3u8
            """);

        Assert.Equal("1080p60 1080p30-high 1080p30 720p 360p audio-only", Names(HlsVariantSelector.Rank(master)));
        Assert.Equal("1080p60", Names([HlsVariantSelector.Choose(master).Variant]));
    }

    [Fact]
    public void ForTheSamePicture_Mp4CodecsAreChosen_ButABetterPictureStillWins()
    {
        var master = Master("""
            #EXT-X-STREAM-INF:BANDWIDTH=9000000,RESOLUTION=1920x1080,CODECS="vp09.00.40.08,opus"
            vp9-1080.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1920x1080,CODECS="hvc1.2.4.L123.B0,ec-3"
            hevc-1080.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,CODECS="avc1.640028,mp4a.40.2"
            avc-1080.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=18000000,RESOLUTION=3840x2160,CODECS="vp09.00.51.08,opus"
            vp9-2160.m3u8
            """);

        Assert.Equal("vp9-2160 avc-1080 hevc-1080 vp9-1080", Names(HlsVariantSelector.Rank(master)));
        Assert.Equal(StreamContainer.WebM, HlsVariantSelector.Choose(master).Container);
    }

    [Theory]
    [InlineData(null, "1080p")]
    [InlineData(1080, "1080p")]
    [InlineData(720, "720p")]
    [InlineData(719, "360p")]
    [InlineData(100, "360p")] // Nothing that small: the smallest picture, not the audio-only stream.
    public void AMaximumHeight_PicksTheBestQualityThatFits(int? maxHeight, string expected)
    {
        var master = Master("""
            #EXT-X-STREAM-INF:BANDWIDTH=64000,CODECS="mp4a.40.2"
            audio.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360
            360p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080
            1080p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1280x720
            720p.m3u8
            """);

        Assert.Equal(expected, Names([HlsVariantSelector.Choose(master, maxHeight: maxHeight).Variant]));
    }

    [Fact]
    public void AnAudioOnlyStream_PicksTheHighestBandwidth()
    {
        var master = Master("""
            #EXT-X-STREAM-INF:BANDWIDTH=64000,CODECS="mp4a.40.5"
            low.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=256000,CODECS="mp4a.40.2"
            high.m3u8
            """);

        var choice = HlsVariantSelector.Choose(master);

        Assert.Equal("high", Names([choice.Variant]));
        Assert.False(choice.Variant.HasVideo);
        Assert.Equal(StreamContainer.Mp4, choice.Container);
    }

    private const string Languages = """
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",LANGUAGE="en",AUTOSELECT=YES,URI="audio/en.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Français",LANGUAGE="fr-CA",DEFAULT=YES,AUTOSELECT=YES,URI="audio/fr.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Commentary",LANGUAGE="en",URI="audio/commentary.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="other",NAME="Deutsch",LANGUAGE="de",DEFAULT=YES,URI="audio/de.m3u8"
        #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="English",LANGUAGE="en",URI="subs/en.m3u8"
        #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="Español",LANGUAGE="es",URI="subs/es.m3u8"
        #EXT-X-MEDIA:TYPE=CLOSED-CAPTIONS,GROUP-ID="cc",NAME="CC",INSTREAM-ID="CC1"
        #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1920x1080,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud",SUBTITLES="subs",CLOSED-CAPTIONS="cc"
        1080p.m3u8
        """;

    [Theory]
    [InlineData("en-GB", "audio/en.m3u8")] // The user's language, then the one picked automatically.
    [InlineData("fr", "audio/fr.m3u8")]
    [InlineData("ja", "audio/fr.m3u8")] // Not on offer: the playlist's default.
    public void TheAudioTrack_IsInTheUsersLanguage_OrTheDefault(string language, string expected)
    {
        var choice = HlsVariantSelector.Choose(Master(Languages), language);

        Assert.Equal(new Uri(Base, expected), choice.Audio!.Uri);
        Assert.Equal(["subs/en.m3u8", "subs/es.m3u8"], choice.Subtitles.Select(s => Base.MakeRelativeUri(s.Uri!).ToString()));
    }

    [Fact]
    public void AudioInsideTheVideoStream_NeedsNoSeparateTrack()
    {
        var master = Master("""
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Main",LANGUAGE="en",DEFAULT=YES
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Described",LANGUAGE="en",URI="described.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=5000000,RESOLUTION=1280x720,AUDIO="aud"
            720p.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=640x360
            360p.m3u8
            """);

        var best = HlsVariantSelector.Choose(master, "en");
        Assert.Null(best.Audio);
        Assert.Empty(best.Subtitles);
        Assert.Null(HlsVariantSelector.Select(master, master.Variants[1], "en").Audio);
    }

    [Fact]
    public void AMasterPlaylistWithNoQualities_CantBeChosenFrom()
    {
        var empty = new HlsMasterPlaylist(Base, [], []);

        Assert.Throws<HlsPlaylistException>(() => HlsVariantSelector.Choose(empty));
    }

    [Theory]
    [InlineData("avc1.640028,mp4a.40.2", StreamContainer.Mp4)]
    [InlineData("hvc1.2.4.L123.B0,ec-3", StreamContainer.Mp4)]
    [InlineData("hev1.1.6.L93.B0, ac-3", StreamContainer.Mp4)]
    [InlineData("dvh1.05.06,mp4a.40.2", StreamContainer.Mp4)]
    [InlineData("av01.0.08M.08,mp4a.40.2", StreamContainer.Mp4)]
    [InlineData("AVC1.640028,MP4A.40.2,wvtt", StreamContainer.Mp4)] // Subtitles don't count, nor does case.
    [InlineData("mp4a.40.34", StreamContainer.Mp4)] // MP3
    [InlineData("", StreamContainer.Mp4)] // Not stated: usually H.264 and AAC.
    [InlineData("vp09.00.40.08,opus", StreamContainer.WebM)]
    [InlineData("vp8,vorbis", StreamContainer.WebM)]
    [InlineData("av01.0.08M.08,opus", StreamContainer.WebM)]
    [InlineData("avc1.640028,opus", StreamContainer.Mkv)]
    [InlineData("vp09.00.40.08,mp4a.40.2", StreamContainer.Mkv)]
    [InlineData("avc1.640028,flac", StreamContainer.Mkv)]
    [InlineData("something-new", StreamContainer.Mkv)]
    public void TheContainer_FollowsTheCodecs(string codecs, StreamContainer expected)
    {
        Assert.Equal(expected, StreamCodecs.ContainerFor(StreamCodecs.Split(codecs)));
    }

    [Fact]
    public void Aes128Segments_AreDecrypted()
    {
        byte[] key = TestData.RandomBytes(16, seed: 3);
        byte[] iv = new HlsKey(Base, null).IvFor(121);
        byte[] segment = TestData.RandomBytes(188 * 20, seed: 4);
        using var aes = Aes.Create();
        aes.Key = key;
        byte[] encrypted = aes.EncryptCbc(segment, iv, PaddingMode.PKCS7);

        Assert.Equal(segment, HlsDecryption.Decrypt(encrypted, key, iv));

        // A wrong key isn't always noticed here (the padding can look right by chance); the garbage it gives is then
        // refused by the segment check as an unknown format. A segment cut short always is.
        var cutShort = Assert.Throws<DownloadException>(() => HlsDecryption.Decrypt(encrypted.AsSpan(0, encrypted.Length - 5), key, iv));
        Assert.Equal("A segment couldn't be decrypted with the stream's key.", cutShort.Message);
        Assert.False(ContentProtection.CheckSegment(HlsDecryption.Decrypt(encrypted, TestData.RandomBytes(16, seed: 5), iv)).IsAllowed);
        var shortKey = Assert.Throws<DownloadException>(() => HlsDecryption.Decrypt(encrypted, key.AsSpan(0, 8), iv));
        Assert.Equal("The stream's key isn't valid: it is 8 bytes rather than 16.", shortKey.Message);
    }
}
