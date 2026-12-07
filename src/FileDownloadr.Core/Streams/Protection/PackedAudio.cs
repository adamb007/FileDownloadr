namespace FileDownloadr.Core.Streams.Protection;

/// <summary>
/// HLS packed audio: AAC (ADTS), MP3 or AC-3 frames, usually after an ID3 tag. These carry no protection signalling of
/// their own; SAMPLE-AES for them is declared in the playlist, which is checked separately.
/// </summary>
internal static class PackedAudio
{
    public static bool LooksLikePackedAudio(ReadOnlySpan<byte> data) => data.StartsWith("ID3"u8) || IsAudioFrame(data);

    public static ProtectionCheck Check(ReadOnlySpan<byte> data)
    {
        while (data.StartsWith("ID3"u8))
        {
            if (data.Length < 10)
                return ProtectionCheck.Uncertain("The audio segment ends part-way through its ID3 tag.");
            int size = (data[6] & 0x7F) << 21 | (data[7] & 0x7F) << 14 | (data[8] & 0x7F) << 7 | (data[9] & 0x7F);
            bool hasFooter = (data[5] & 0x10) != 0;
            int tagLength = 10 + size + (hasFooter ? 10 : 0);
            if (tagLength > data.Length)
                return ProtectionCheck.Uncertain("The audio segment ends part-way through its ID3 tag.");
            data = data[tagLength..];
        }

        return IsAudioFrame(data)
            ? ProtectionCheck.Clear
            : ProtectionCheck.Uncertain("The segment isn't in a format that can be checked.");
    }

    /// <summary>An MPEG audio or ADTS frame sync (11 set bits), or an AC-3 / E-AC-3 sync word.</summary>
    private static bool IsAudioFrame(ReadOnlySpan<byte> data) =>
        data.Length >= 2 && ((data[0] == 0xFF && (data[1] & 0xE0) == 0xE0) || (data[0] == 0x0B && data[1] == 0x77));
}
