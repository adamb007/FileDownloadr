using CommunityToolkit.Mvvm.ComponentModel;

namespace FileDownloadr.App.ViewModels;

/// <summary>The "Custom speed limit" dialog: a number and a unit.</summary>
public sealed partial class CustomSpeedLimitViewModel : ObservableObject
{
    private const long KB = 1024;
    private const long MB = 1024 * 1024;

    /// <param name="what">What's being limited, e.g. "all downloads" or a file name.</param>
    /// <param name="current">The current limit in bytes per second; 0 means unlimited.</param>
    public CustomSpeedLimitViewModel(string what, long current)
    {
        Message = $"Limit the speed of {what} to:";
        decimal megabytes = current / (decimal)MB;
        if (current >= MB && decimal.Round(megabytes, 1) == megabytes)
        {
            Amount = megabytes;
            Unit = MegabytesPerSecond;
        }
        else
        {
            Amount = current > 0 ? Math.Max(1, Math.Round(current / (decimal)KB)) : 500;
            Unit = KilobytesPerSecond;
        }
    }

    public const string KilobytesPerSecond = "KB/s";
    public const string MegabytesPerSecond = "MB/s";

    /// <summary>The largest number the box takes (in MB/s, about 100 GB/s).</summary>
    public const decimal MaxAmount = 100_000;

    public static IReadOnlyList<string> Units { get; } = [KilobytesPerSecond, MegabytesPerSecond];

    public string Message { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BytesPerSecond), nameof(IsValid))]
    public partial decimal? Amount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BytesPerSecond), nameof(IsValid))]
    public partial string Unit { get; set; }

    /// <summary>The limit entered, or null if it isn't a usable one.</summary>
    public long? BytesPerSecond
    {
        get
        {
            if (Amount is not decimal amount || amount <= 0 || amount > MaxAmount)
                return null;
            long bytes = (long)Math.Round(amount * (Unit == MegabytesPerSecond ? MB : KB));
            return bytes >= KB ? bytes : null;
        }
    }

    public bool IsValid => BytesPerSecond is not null;
}
