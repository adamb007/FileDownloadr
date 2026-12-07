using System.Text;
using System.Xml;

namespace FileDownloadr.Core.Streams.Protection;

/// <summary>
/// The rules for text subtitles: a WebVTT file, or a TTML document. Both are plain text, which no DRM system encrypts
/// (an HLS AES-128 piece is checked after it is decrypted), so a file that really is one of them is clear. Anything
/// that only starts like one (a damaged file, another XML document) is uncertain. Subtitles inside fragmented MP4
/// (<c>wvtt</c>, <c>stpp</c>) are checked by the MP4 rules instead.
/// </summary>
internal static class SubtitleText
{
    private const int MaxDepth = 64;

    public static bool LooksLikeText(ReadOnlySpan<byte> data)
    {
        data = WithoutBom(data);
        if (data.StartsWith("WEBVTT"u8))
            return true;
        int i = 0;
        while (i < data.Length && data[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            i++;
        return i < data.Length && data[i] == (byte)'<';
    }

    public static ProtectionCheck Check(ReadOnlySpan<byte> data)
    {
        data = WithoutBom(data);
        if (data.StartsWith("WEBVTT"u8))
        {
            return data.Length == 6 || data[6] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'
                ? ProtectionCheck.Clear
                : ProtectionCheck.Uncertain("The subtitles aren't a WebVTT file.");
        }

        return IsTtml(data) ? ProtectionCheck.Clear : ProtectionCheck.Uncertain("The segment isn't in a format that can be checked.");
    }

    /// <summary>A whole, well-formed XML document whose root is TTML's <c>tt</c> element.</summary>
    private static bool IsTtml(ReadOnlySpan<byte> data)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = StreamFetcher.MaxSegmentBytes,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data.ToArray()), settings);
            bool sawRoot = false;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                if (!sawRoot && reader.LocalName != "tt")
                    return false;
                sawRoot = true;
                if (reader.Depth > MaxDepth)
                    return false;
            }

            return sawRoot;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static ReadOnlySpan<byte> WithoutBom(ReadOnlySpan<byte> data) =>
        data.StartsWith(Encoding.UTF8.Preamble) ? data[Encoding.UTF8.Preamble.Length..] : data;
}
