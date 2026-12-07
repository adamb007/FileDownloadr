using System.Security.Cryptography;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Streams.Hls;

/// <summary>
/// HLS AES-128: whole segments encrypted with AES-128-CBC and PKCS#7 padding, with a key the site serves openly. This is
/// transport encryption, not DRM; the protection check has already refused everything else (CLAUDE.md, rule 1).
/// </summary>
public static class HlsDecryption
{
    public const int KeyLength = 16;

    public static byte[] Decrypt(ReadOnlySpan<byte> segment, ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        if (key.Length != KeyLength)
            throw new DownloadException($"The stream's key isn't valid: it is {key.Length} bytes rather than {KeyLength}.");
        if (iv.Length != KeyLength)
            throw new ArgumentException("The IV must be 16 bytes.", nameof(iv));

        using var aes = Aes.Create();
        aes.Key = key.ToArray();
        try
        {
            return aes.DecryptCbc(segment, iv, PaddingMode.PKCS7);
        }
        catch (CryptographicException ex)
        {
            throw new DownloadException("A segment couldn't be decrypted with the stream's key.", ex);
        }
    }
}
