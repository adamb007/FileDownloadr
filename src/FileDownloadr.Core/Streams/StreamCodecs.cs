namespace FileDownloadr.Core.Streams;

/// <summary>The file a stream is saved as, chosen by its codecs (CLAUDE.md, rule 2). Streams are remuxed, never re-encoded.</summary>
public enum StreamContainer
{
    /// <summary>H.264 / H.265 / AV1 video with AAC / MP3 / AC-3 / E-AC-3 audio. The default.</summary>
    Mp4,

    /// <summary>VP8 / VP9 / AV1 video with Opus / Vorbis audio.</summary>
    WebM,

    /// <summary>Anything that fits neither.</summary>
    Mkv,
}

/// <summary>Reads codec strings as playlists and manifests give them (RFC 6381, such as <c>avc1.640028</c>).</summary>
public static class StreamCodecs
{
    private static readonly string[] Mp4Video = ["avc1", "avc3", "hvc1", "hev1", "dvh1", "dvhe", "dva1", "dvav", "av01"];
    private static readonly string[] Mp4Audio = ["mp4a", "ac-3", "ec-3", "mp3"];
    private static readonly string[] WebMVideo = ["vp08", "vp8", "vp09", "vp9", "av01"];
    private static readonly string[] WebMAudio = ["opus", "vorbis"];

    /// <summary>Subtitle and caption codecs, which are saved separately and don't affect the container.</summary>
    private static readonly string[] Text = ["wvtt", "stpp", "tx3g", "c608", "c708"];

    private static readonly string[] Video = [.. Mp4Video, .. WebMVideo, "vp10", "mp4v", "theora", "avc2", "avc4"];

    /// <summary>
    /// The container for these codecs. An empty list (a playlist that doesn't say) is taken as MP4, the usual case;
    /// codecs that aren't recognised give MKV.
    /// </summary>
    public static StreamContainer ContainerFor(IEnumerable<string> codecs)
    {
        var media = codecs.Select(Family).Where(family => family.Length > 0 && !Text.Contains(family)).ToList();
        if (media.All(family => Mp4Video.Contains(family) || Mp4Audio.Contains(family)))
            return StreamContainer.Mp4;
        if (media.All(family => WebMVideo.Contains(family) || WebMAudio.Contains(family)))
            return StreamContainer.WebM;
        return StreamContainer.Mkv;
    }

    public static bool IsVideo(string codec) => Video.Contains(Family(codec));

    /// <summary>The part before the first dot, lower case: <c>avc1</c> for <c>avc1.640028</c>.</summary>
    public static string Family(string codec)
    {
        string trimmed = codec.Trim();
        int dot = trimmed.IndexOf('.');
        return (dot < 0 ? trimmed : trimmed[..dot]).ToLowerInvariant();
    }

    /// <summary>Splits a comma-separated codec list.</summary>
    public static IReadOnlyList<string> Split(string? codecs) =>
        string.IsNullOrWhiteSpace(codecs)
            ? []
            : [.. codecs.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
}

/// <summary>How a stream's file is named and described for each container.</summary>
public static class StreamContainers
{
    /// <summary>".mp4", ".webm" or ".mkv".</summary>
    public static string FileExtension(this StreamContainer container) => container switch
    {
        StreamContainer.WebM => ".webm",
        StreamContainer.Mkv => ".mkv",
        _ => ".mp4",
    };

    public static string ContentType(this StreamContainer container) => container switch
    {
        StreamContainer.WebM => "video/webm",
        StreamContainer.Mkv => "video/x-matroska",
        _ => "video/mp4",
    };
}
