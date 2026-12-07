namespace FileDownloadr.Core.Streams;

/// <summary>
/// One quality a stream is offered in (an HLS variant or a DASH representation), as the user is asked to choose
/// between them. Only those that can be saved are offered.
/// </summary>
public sealed record StreamQuality
{
    public int? Width { get; init; }

    public int? Height { get; init; }

    public double? FrameRate { get; init; }

    /// <summary>Peak bits per second.</summary>
    public long Bandwidth { get; init; }

    public long? AverageBandwidth { get; init; }

    public IReadOnlyList<string> Codecs { get; init; } = [];

    public bool HasVideo => Height is not null || Codecs.Any(StreamCodecs.IsVideo);

    /// <summary>"1920×1080", or null when the stream doesn't say.</summary>
    public string? Resolution => Width is { } w && Height is { } h ? $"{w}×{h}" : null;
}
