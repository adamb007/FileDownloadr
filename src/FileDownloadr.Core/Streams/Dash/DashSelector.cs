using System.Globalization;

namespace FileDownloadr.Core.Streams.Dash;

/// <summary>What to download from a period: the chosen quality (video, or audio for an audio-only stream) and the
/// separate audio that goes with it.</summary>
public sealed record DashSelection(DashPeriod Period, DashAdaptationSet MainSet, DashRepresentation Main, DashAdaptationSet? AudioSet, DashRepresentation? Audio)
{
    /// <summary>Every codec the saved file will have.</summary>
    public IReadOnlyList<string> Codecs => [.. Main.Codecs, .. Audio?.Codecs ?? []];

    /// <summary>The file to save as, from the codecs (CLAUDE.md, rule 2).</summary>
    public StreamContainer Container => StreamCodecs.ContainerFor(Codecs);
}

/// <summary>
/// The identity of a chosen representation, kept so that a resumed download, or a later period, finds the same one
/// again: by its id when it has one, else by its adaptation set's position (among those of its kind) and the closest
/// picture and bit rate.
/// </summary>
public sealed record DashRepresentationKey
{
    public string? Id { get; init; }

    public DashContentType ContentType { get; init; }

    /// <summary>Its adaptation set's position among the period's adaptation sets of the same kind, from 0.</summary>
    public int AdaptationSetPosition { get; init; }

    public string? Language { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public long Bandwidth { get; init; }

    public string? Codecs { get; init; }

    public static DashRepresentationKey For(DashPeriod period, DashAdaptationSet set, DashRepresentation representation)
    {
        ArgumentNullException.ThrowIfNull(period);
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(representation);
        return new DashRepresentationKey
        {
            Id = representation.Id,
            ContentType = set.ContentType,
            AdaptationSetPosition = DashSelector.SetsOf(period, set.ContentType).ToList().IndexOf(set),
            Language = set.Language,
            Width = representation.Width,
            Height = representation.Height,
            Bandwidth = representation.Bandwidth,
            Codecs = string.Join(",", representation.Codecs),
        };
    }

    /// <summary>The same representation in <paramref name="period"/> (or the closest one), or null when the period has none of its kind.</summary>
    public DashRepresentation? FindIn(DashPeriod period)
    {
        ArgumentNullException.ThrowIfNull(period);
        var sets = DashSelector.SetsOf(period, ContentType).Where(s => s.Representations.Count > 0).ToList();
        if (sets.Count == 0)
            return null;

        if (Id is not null && sets.SelectMany(s => s.Representations).FirstOrDefault(r => r.Id == Id) is { } same)
            return same;

        bool Matches(DashAdaptationSet set) => Language is null || string.Equals(set.Language, Language, StringComparison.OrdinalIgnoreCase);
        var set = AdaptationSetPosition >= 0 && AdaptationSetPosition < sets.Count && Matches(sets[AdaptationSetPosition])
            ? sets[AdaptationSetPosition]
            : sets.FirstOrDefault(Matches) ?? sets[Math.Clamp(AdaptationSetPosition, 0, sets.Count - 1)];
        return set.Representations
            .OrderBy(r => Math.Abs((r.Height ?? 0) - (Height ?? 0)))
            .ThenBy(r => string.Equals(string.Join(",", r.Codecs), Codecs, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => Math.Abs(r.Bandwidth - Bandwidth))
            .First();
    }
}

/// <summary>Chooses a quality: the best by default, preferring codecs that go in MP4 (CLAUDE.md, rule 2), and its audio.</summary>
public static class DashSelector
{
    /// <summary>Roles of audio that goes alongside the main audio rather than instead of it.</summary>
    private static readonly string[] AlternativeRoles = ["alternate", "commentary", "supplementary", "description", "enhanced-audio-intelligibility", "emergency"];

    /// <summary>The adaptation sets of one kind that can be downloaded (not key frames only, for fast-forwarding).</summary>
    public static IEnumerable<DashAdaptationSet> SetsOf(DashPeriod period, DashContentType type)
    {
        ArgumentNullException.ThrowIfNull(period);
        return period.AdaptationSets.Where(s => !s.IsTrickMode && s.ContentType == type);
    }

    /// <summary>The period whose qualities are offered: live, the latest; otherwise the first with anything to download.</summary>
    public static DashPeriod PeriodOf(DashManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var usable = manifest.Periods.Where(p => Rank(p).Count > 0).ToList();
        if (usable.Count == 0)
            throw new DashManifestException("The stream's manifest has no video or audio to download.");
        return manifest.IsDynamic ? usable[^1] : usable[0];
    }

    /// <summary>
    /// The qualities on offer, best first: the video representations by picture size, then frame rate, then codecs
    /// that go in MP4 for the same picture, then bit rate. A stream with no video offers its audio instead, in the
    /// user's language first.
    /// </summary>
    public static IReadOnlyList<(DashAdaptationSet Set, DashRepresentation Representation)> Rank(DashPeriod period, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(period);
        var video = SetsOf(period, DashContentType.Video).SelectMany(s => s.Representations.Select(r => (Set: s, Representation: r))).ToList();
        if (video.Count > 0)
        {
            return
            [
                .. video
                    .OrderByDescending(v => v.Representation.Height ?? 0)
                    .ThenByDescending(v => v.Representation.Pixels)
                    .ThenByDescending(v => Math.Round(v.Representation.FrameRate ?? 0))
                    .ThenByDescending(v => StreamCodecs.ContainerFor(v.Representation.Codecs) == StreamContainer.Mp4)
                    .ThenByDescending(v => v.Representation.Bandwidth),
            ];
        }

        language ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return
        [
            .. RankAudio(SetsOf(period, DashContentType.Audio), language, codecs => StreamCodecs.ContainerFor(codecs) == StreamContainer.Mp4),
        ];
    }

    /// <summary>The best quality (no taller than <paramref name="maxHeight"/>, if given, or else the smallest) and its audio.</summary>
    /// <param name="language">The audio language to prefer (such as "en"); by default, the user's.</param>
    public static DashSelection Choose(DashManifest manifest, string? language = null, int? maxHeight = null)
    {
        var period = PeriodOf(manifest);
        var ranked = Rank(period, language);
        if (maxHeight is { } limit && ranked.Count > 0 && ranked[0].Representation.HasVideo)
        {
            var fitting = ranked.Where(v => v.Representation.Height is null || v.Representation.Height <= limit).ToList();
            ranked = fitting.Count > 0 ? fitting : [.. ranked.OrderBy(v => v.Representation.Height ?? 0).ThenBy(v => v.Representation.Pixels).Take(1)];
        }

        var (set, best) = ranked[0];
        return Select(period, set, best, language);
    }

    /// <summary>A particular quality and the audio that goes best with it.</summary>
    public static DashSelection Select(DashPeriod period, DashAdaptationSet set, DashRepresentation representation, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(set);
        ArgumentNullException.ThrowIfNull(representation);
        if (set.ContentType != DashContentType.Video || representation.Codecs.Any(c => !StreamCodecs.IsVideo(c)))
            return new DashSelection(period, set, representation, null, null); // Audio only, or the audio is inside the video.

        language ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        var family = StreamCodecs.ContainerFor(representation.Codecs);
        var audio = RankAudio(SetsOf(period, DashContentType.Audio), language,
                codecs => StreamCodecs.ContainerFor([.. representation.Codecs, .. codecs]) == family)
            .Select(a => ((DashAdaptationSet, DashRepresentation)?)a)
            .FirstOrDefault();
        return new DashSelection(period, set, representation, audio?.Item1, audio?.Item2);
    }

    /// <summary>
    /// Audio, best first: in the user's language; not commentary or description; then, in the user's language, a codec
    /// that fits the video's file (<paramref name="fits"/>, so the file stays MP4 where it can, CLAUDE.md rule 2) before the
    /// main role, but otherwise the main role (the original language, say) first; then the highest bit rate.
    /// </summary>
    private static IEnumerable<(DashAdaptationSet Set, DashRepresentation Representation)> RankAudio(
        IEnumerable<DashAdaptationSet> sets, string language, Func<IReadOnlyList<string>, bool> fits) =>
        sets.SelectMany(s => s.Representations.Select(r => (Set: s, Representation: r)))
            .Select(a => (a.Set, a.Representation, Same: SameLanguage(a.Set.Language, language), Fits: fits(a.Representation.Codecs), Main: IsMain(a.Set)))
            .OrderByDescending(a => a.Same)
            .ThenByDescending(a => !a.Set.Roles.Any(role => AlternativeRoles.Contains(role, StringComparer.OrdinalIgnoreCase)))
            .ThenByDescending(a => a.Same ? a.Fits : a.Main)
            .ThenByDescending(a => a.Same ? a.Main : a.Fits)
            .ThenByDescending(a => a.Representation.Bandwidth)
            .Select(a => (a.Set, a.Representation));

    /// <summary>
    /// The subtitle tracks to save alongside: from each text adaptation set (a language, or forced subtitles, or
    /// captions), the representation in WebVTT if there is one, else TTML. Image subtitles and captions carried inside the
    /// video (CEA-608/708) aren't offered.
    /// </summary>
    public static IReadOnlyList<Subtitles.StreamSubtitleTrack> SubtitlesOf(DashPeriod period)
    {
        ArgumentNullException.ThrowIfNull(period);
        var tracks = new List<Subtitles.StreamSubtitleTrack>();
        foreach (var set in SetsOf(period, DashContentType.Text))
        {
            var representation = set.Representations.Where(IsSavableText).OrderBy(r => IsWebVtt(r) ? 0 : 1).FirstOrDefault();
            if (representation is null)
                continue;
            tracks.Add(new Subtitles.StreamSubtitleTrack
            {
                Language = set.Language,
                IsForced = set.Roles.Any(role => role.Equals("forced-subtitle", StringComparison.OrdinalIgnoreCase)),
                IsForHearingImpaired = set.Roles.Any(role => role.Equals("caption", StringComparison.OrdinalIgnoreCase)),
                Representation = DashRepresentationKey.For(period, set, representation),
            });
        }

        return tracks;
    }

    private static bool IsWebVtt(DashRepresentation representation) =>
        representation.Codecs.Any(c => StreamCodecs.Family(c) == "wvtt")
        || string.Equals(representation.MimeType, "text/vtt", StringComparison.OrdinalIgnoreCase);

    private static bool IsSavableText(DashRepresentation representation)
    {
        // TTML image profiles (im1i, im2i) are pictures, not text.
        if (representation.Codecs.Any(c => c.Contains("im1i", StringComparison.OrdinalIgnoreCase) || c.Contains("im2i", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (representation.Codecs.Count > 0)
            return representation.Codecs.All(c => StreamCodecs.Family(c) is "wvtt" or "stpp");
        return representation.MimeType?.ToLowerInvariant() is "text/vtt" or "application/ttml+xml";
    }

    private static bool IsMain(DashAdaptationSet set) => set.Roles.Contains("main", StringComparer.OrdinalIgnoreCase);

    /// <summary>"en", "en-GB", "EN-us" and "eng" are all English.</summary>
    internal static bool SameLanguage(string? tag, string language)
    {
        if (string.IsNullOrEmpty(tag) || string.IsNullOrEmpty(language))
            return false;
        static string Primary(string value) => value.Split('-', '_')[0].ToLowerInvariant();
        string wanted = Primary(language), given = Primary(tag);
        if (wanted == given)
            return true;
        try
        {
            var culture = CultureInfo.GetCultureInfo(wanted);
            return culture.ThreeLetterISOLanguageName == given || culture.TwoLetterISOLanguageName == given;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }
}
