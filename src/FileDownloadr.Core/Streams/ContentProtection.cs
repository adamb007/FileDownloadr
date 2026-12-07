using FileDownloadr.Core.Streams.Protection;

namespace FileDownloadr.Core.Streams;

/// <summary>
/// The content-protection check (CLAUDE.md, rule 1). Every stream download passes through it before anything is saved:
/// every playlist or manifest, every init segment, and media segments as well (defence in depth). It fails closed:
/// anything it can't read or doesn't recognise is <see cref="ProtectionStatus.Uncertain"/>, which is refused exactly
/// like <see cref="ProtectionStatus.Protected"/>. There is deliberately no option to skip or override it.
/// </summary>
public static class ContentProtection
{
    /// <summary>
    /// Checks an HLS playlist, master or media. Allowed: no keys, and <c>METHOD=AES-128</c> with no <c>KEYFORMAT</c> or
    /// <c>KEYFORMAT="identity"</c>. Each media playlist must be checked too, not only the master.
    /// </summary>
    public static ProtectionCheck CheckHlsPlaylist(string playlist) => HlsProtection.Check(playlist);

    /// <summary>Checks a DASH manifest (MPD). Any <c>ContentProtection</c> element means protected.</summary>
    public static ProtectionCheck CheckDashManifest(string manifest) => DashProtection.Check(manifest);

    /// <summary>
    /// Checks an init or media segment: fragmented MP4 / CMAF, MPEG-TS, WebM, packed audio (AAC, MP3, AC-3 with
    /// an optional ID3 tag), or text subtitles (WebVTT, TTML). Segments sent with HLS AES-128 must be decrypted first.
    /// Any other format is uncertain.
    /// </summary>
    public static ProtectionCheck CheckSegment(ReadOnlySpan<byte> segment)
    {
        if (segment.IsEmpty)
            return ProtectionCheck.Uncertain("The segment is empty.");

        try
        {
            if (TsProtection.LooksLikeTs(segment))
                return TsProtection.Check(segment);
            if (WebMProtection.LooksLikeWebM(segment))
                return WebMProtection.Check(segment);
            if (PackedAudio.LooksLikePackedAudio(segment))
                return PackedAudio.Check(segment);
            if (SubtitleText.LooksLikeText(segment))
                return SubtitleText.Check(segment);
            return Mp4Protection.Check(segment);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            return ProtectionCheck.Uncertain("The segment is damaged or incomplete, so it couldn't be checked.");
        }
    }

    /// <summary>Throws <see cref="ContentProtectedException"/> unless the check found nothing.</summary>
    public static void EnsureAllowed(ProtectionCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (!check.IsAllowed)
            throw new ContentProtectedException(check);
    }
}
