using System.Globalization;

namespace FileDownloadr.Core.Streams.Hls;

/// <summary>What to download from a master playlist: one quality, and the separate tracks it uses.</summary>
/// <param name="Audio">The audio track's own playlist, or null when the audio is inside the variant's stream.</param>
/// <param name="Subtitles">Subtitle tracks that have their own playlists, to save alongside.</param>
public sealed record HlsSelection(HlsVariant Variant, HlsRendition? Audio, IReadOnlyList<HlsRendition> Subtitles)
{
    public StreamContainer Container => StreamCodecs.ContainerFor(Variant.Codecs);
}

/// <summary>Chooses a quality: the best by default, preferring codecs that go in MP4 (CLAUDE.md, rule 2).</summary>
public static class HlsVariantSelector
{
    /// <summary>
    /// The variants, best first: video before audio only, then the most pixels, then the highest frame rate; for the
    /// same picture, codecs that go in MP4 come first, then the highest bandwidth.
    /// </summary>
    public static IReadOnlyList<HlsVariant> Rank(HlsMasterPlaylist master) =>
    [
        .. master.Variants
            .OrderByDescending(v => v.HasVideo)
            .ThenByDescending(v => v.Pixels)
            .ThenByDescending(v => Math.Round(v.FrameRate ?? 0))
            .ThenByDescending(v => StreamCodecs.ContainerFor(v.Codecs) == StreamContainer.Mp4)
            .ThenByDescending(v => v.Bandwidth)
            .ThenByDescending(v => v.AverageBandwidth ?? 0),
    ];

    /// <summary>The best quality and its tracks. Throws <see cref="HlsPlaylistException"/> when there are no qualities.</summary>
    /// <param name="language">The audio language to prefer (such as "en"); by default, the user's.</param>
    /// <param name="maxHeight">The tallest picture wanted (such as 720); the smallest on offer if none is that small.</param>
    public static HlsSelection Choose(HlsMasterPlaylist master, string? language = null, int? maxHeight = null) =>
        Limit(Rank(master), maxHeight) is [var best, ..]
            ? Select(master, best, language)
            : throw new HlsPlaylistException("The stream's playlist has no qualities to download.");

    /// <summary>The ranked qualities no taller than <paramref name="maxHeight"/>, or else the smallest one.</summary>
    private static IReadOnlyList<HlsVariant> Limit(IReadOnlyList<HlsVariant> ranked, int? maxHeight)
    {
        if (maxHeight is not { } limit)
            return ranked;
        var fitting = ranked.Where(v => v.HasVideo && (v.Height is null || v.Height <= limit)).ToList();
        if (fitting.Count > 0)
            return fitting;
        var smallest = ranked.Where(v => v.HasVideo).OrderBy(v => v.Pixels).Take(1).ToList();
        return smallest.Count > 0 ? smallest : ranked; // Audio only: the height doesn't matter.
    }

    /// <summary>A particular quality and its tracks.</summary>
    public static HlsSelection Select(HlsMasterPlaylist master, HlsVariant variant, string? language = null)
    {
        language ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var audio = master.Group(HlsRenditionType.Audio, variant.AudioGroup)
            .Select((rendition, index) => (rendition, index))
            .OrderByDescending(r => SameLanguage(r.rendition.Language, language))
            .ThenByDescending(r => r.rendition.IsDefault)
            .ThenByDescending(r => r.rendition.AutoSelect)
            .ThenBy(r => r.index)
            .Select(r => r.rendition)
            .FirstOrDefault();
        var subtitles = master.Group(HlsRenditionType.Subtitles, variant.SubtitlesGroup).Where(r => r.Uri is not null).ToList();
        return new HlsSelection(variant, audio?.Uri is null ? null : audio, subtitles);
    }

    /// <summary>"en", "en-GB" and "EN-us" are all English.</summary>
    private static bool SameLanguage(string? tag, string language)
    {
        if (string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(language))
            return false;
        static string Primary(string value) => value.Split('-', '_')[0];
        return string.Equals(Primary(tag), Primary(language), StringComparison.OrdinalIgnoreCase);
    }
}
