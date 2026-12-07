using FileDownloadr.App.Services;
using FileDownloadr.Core.Streams;

namespace FileDownloadr.App.ViewModels;

/// <summary>One quality a stream is offered in, as the Add Download dialog lists it: "1080p · 5.0 Mbit/s".</summary>
public sealed record QualityChoice(string Label, StreamQuality Variant)
{
    /// <summary>
    /// The qualities, in the order given (best first), labelled with their picture and bit rate, and their video codec
    /// when more than one is on offer. Qualities that would look the same (often the same video with other audio) are
    /// listed once, as the first of them.
    /// </summary>
    public static IReadOnlyList<QualityChoice> For(IReadOnlyList<StreamQuality> variants)
    {
        bool showCodec = variants.Select(VideoCodec).Where(c => c is not null).Distinct().Count() > 1;
        var seen = new HashSet<string>();
        var choices = new List<QualityChoice>();
        foreach (var variant in variants)
        {
            string picture = Format.StreamQuality(variant.Height, variant.FrameRate, !variant.HasVideo)
                ?? variant.Resolution ?? "Video";
            string label = $"{picture} · {Format.BitRate(variant.AverageBandwidth ?? variant.Bandwidth)}";
            if (showCodec && VideoCodec(variant) is { } codec)
                label += $" · {codec}";
            if (seen.Add(label))
                choices.Add(new QualityChoice(label, variant));
        }

        return choices;
    }

    private static string? VideoCodec(StreamQuality variant) =>
        variant.Codecs.Where(StreamCodecs.IsVideo).Select(codec => codec.Split('.')[0].ToLowerInvariant()).FirstOrDefault() switch
        {
            "avc1" or "avc3" => "H.264",
            "hvc1" or "hev1" => "HEVC",
            "dvh1" or "dvhe" or "dva1" or "dvav" => "Dolby Vision",
            "av01" => "AV1",
            "vp09" or "vp9" => "VP9",
            "vp08" or "vp8" => "VP8",
            null => null,
            var other => other,
        };
}
