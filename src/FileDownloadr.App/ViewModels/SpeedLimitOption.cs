using FileDownloadr.App.Services;

namespace FileDownloadr.App.ViewModels;

/// <summary>A speed limit the user can pick from a list.</summary>
public sealed record SpeedLimitOption(string Label, long BytesPerSecond)
{
    private const long KB = 1024;
    private const long MB = 1024 * 1024;

    public static SpeedLimitOption Unlimited { get; } = new("Unlimited", 0);

    public static IReadOnlyList<SpeedLimitOption> Presets { get; } =
    [
        Unlimited,
        new("256 KB/s", 256 * KB),
        new("512 KB/s", 512 * KB),
        new("1 MB/s", 1 * MB),
        new("2 MB/s", 2 * MB),
        new("5 MB/s", 5 * MB),
        new("10 MB/s", 10 * MB),
        new("20 MB/s", 20 * MB),
        new("50 MB/s", 50 * MB),
    ];

    /// <summary>The preset for this limit, or a new option if it isn't one (e.g. from a hand-edited file).</summary>
    public static SpeedLimitOption For(long bytesPerSecond) =>
        Presets.FirstOrDefault(p => p.BytesPerSecond == bytesPerSecond) ?? new(Format.Speed(bytesPerSecond), bytesPerSecond);

    public override string ToString() => Label;
}
