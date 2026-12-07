using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Protection;
using FileDownloadr.Core.Streams.Ts;

namespace FileDownloadr.Core.Streams;

/// <summary>A track's pieces joined into one file, and the extension its format has.</summary>
public sealed record JoinedFile(StreamTrackKind Kind, string Path, string Extension);

/// <summary>
/// Saves a downloaded stream in its own format: each track's pieces joined end to end, every byte unchanged (an init
/// segment is written before the pieces that use it, and again where it changes). MPEG-TS becomes a <c>.ts</c> file,
/// fragmented MP4 a fragmented <c>.mp4</c> (<c>.m4a</c> for audio alone), WebM a <c>.webm</c>, and packed audio an
/// <c>.aac</c>, <c>.mp3</c>, <c>.ac3</c> or <c>.eac3</c> file. Separate audio is a second file. The alternative to
/// <see cref="StreamRemuxer"/>, for people who want the stream as it was sent; neither re-encodes anything (CLAUDE.md,
/// rule 2). Every init and media piece passes the content-protection check again as it is read (rule 1).
/// </summary>
public static class StreamJoiner
{
    private const int CopyBufferSize = 1024 * 1024;

    /// <summary>The suffix added to <c>outputPath</c> for the separate audio track's file.</summary>
    public const string AudioSuffix = ".audio";

    /// <summary>
    /// Joins each track with pieces into a file: the main track (video, or everything when the audio is inside it) to
    /// <paramref name="outputPath"/>, a separate audio track to <paramref name="outputPath"/> + <see cref="AudioSuffix"/>.
    /// Returns them main track first. Throws <see cref="StreamFormatException"/> for a track that mixes formats or
    /// one in a format that isn't recognised.
    /// </summary>
    public static async Task<IReadOnlyList<JoinedFile>> JoinAsync(
        SavedStream download, string outputPath, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        var tracks = download.Tracks.Where(t => t.Segments.Count > 0).OrderBy(t => t.Kind).ToList();
        if (tracks.Count == 0)
            throw new StreamFormatException("it has no audio or video");

        int total = tracks.Sum(t => t.Segments.Count), done = 0;
        var joined = new List<JoinedFile>();
        foreach (var track in tracks)
        {
            string path = track.Kind == StreamTrackKind.Main ? outputPath : outputPath + AudioSuffix;
            string? extension = null;
            string? writtenInit = null;
            var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true);
            await using (output.ConfigureAwait(false))
            {
                foreach (var segment in track.Segments)
                {
                    if (segment.InitPath is { } initPath && initPath != writtenInit)
                    {
                        byte[] init = await ReadCheckedAsync(initPath, cancellationToken).ConfigureAwait(false);
                        Agree(ref extension, InitFormat(init, track.Kind));
                        await output.WriteAsync(init, cancellationToken).ConfigureAwait(false);
                        writtenInit = initPath;
                    }

                    byte[] data = await ReadCheckedAsync(segment.Path, cancellationToken).ConfigureAwait(false);
                    if (segment.InitPath is null)
                        Agree(ref extension, SelfContainedFormat(data));
                    await output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                    progress?.Report((double)++done / total);
                }
            }

            joined.Add(new JoinedFile(track.Kind, path, extension!));
        }

        return joined;
    }

    /// <summary>
    /// The name for a separate audio file saved beside <paramref name="mainPath"/>: the same name with its own
    /// extension ("show.m4a" beside "show.mp4"), or "show (audio).webm" beside "show.webm".
    /// </summary>
    public static string AudioFileName(string mainPath, string extension)
    {
        string name = Path.GetFileNameWithoutExtension(mainPath);
        return string.Equals(Path.GetExtension(mainPath), extension, StringComparison.OrdinalIgnoreCase)
            ? $"{name} (audio){extension}"
            : name + extension;
    }

    /// <summary>A piece, read and checked for protection again before any of it is used.</summary>
    private static async Task<byte[]> ReadCheckedAsync(string path, CancellationToken ct)
    {
        byte[] data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        ContentProtection.EnsureAllowed(ContentProtection.CheckSegment(data));
        return data;
    }

    private static void Agree(ref string? extension, string format)
    {
        if (extension is not null && extension != format)
            throw new StreamFormatException("a track mixes formats, so its pieces can't be joined as they are");
        extension = format;
    }

    /// <summary>The format of pieces that come with an init segment: WebM or fragmented MP4.</summary>
    private static string InitFormat(byte[] init, StreamTrackKind kind)
    {
        if (WebMProtection.LooksLikeWebM(init))
            return ".webm";

        var (_, tracks) = FragmentedMp4.ReadInit(init);
        bool hasVideo = tracks.Any(t => t.Handler == "vide");
        return hasVideo || (kind == StreamTrackKind.Main && !tracks.Any(t => t.Handler == "soun")) ? ".mp4" : ".m4a";
    }

    /// <summary>The format of pieces that need nothing before them: MPEG-TS or packed audio.</summary>
    private static string SelfContainedFormat(byte[] data)
    {
        if (TsProtection.LooksLikeTs(data))
            return ".ts";
        if (PackedAudio.LooksLikePackedAudio(data))
        {
            return AudioFrames.Detect(AfterId3Tags(data)) switch
            {
                AudioCodec.Aac => ".aac",
                AudioCodec.MpegAudio => ".mp3",
                AudioCodec.Ac3 => ".ac3",
                AudioCodec.Eac3 => ".eac3",
                _ => throw new StreamFormatException("an audio segment's format isn't recognised"),
            };
        }

        throw new StreamFormatException("a segment is in a format that can't be saved");
    }

    private static ReadOnlySpan<byte> AfterId3Tags(ReadOnlySpan<byte> data)
    {
        while (data.Length >= 10 && data.StartsWith("ID3"u8))
        {
            int size = (data[6] & 0x7F) << 21 | (data[7] & 0x7F) << 14 | (data[8] & 0x7F) << 7 | (data[9] & 0x7F);
            int length = 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0);
            if (length > data.Length)
                throw new StreamFormatException("an audio segment's ID3 tag is cut short");
            data = data[length..];
        }

        return data;
    }
}
