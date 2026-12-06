using CommunityToolkit.Mvvm.Input;

namespace FileDownloadr.App.ViewModels;

/// <summary>
/// The speed limit choices for the whole app or one download: the presets, then "Custom…", which asks for
/// any value. The current limit is ticked.
/// </summary>
public sealed class SpeedLimitMenu
{
    private readonly MenuChoice _custom;
    private long _current;

    /// <param name="apply">Sets the limit, in bytes per second (0 for unlimited).</param>
    /// <param name="askForCustom">Asks the user for a limit, starting from the current one; null if they cancel.</param>
    public SpeedLimitMenu(Func<long, Task> apply, Func<long, Task<long?>> askForCustom)
    {
        var presets = SpeedLimitOption.Presets
            .Select(p => new MenuChoice(p.Label, new AsyncRelayCommand(() => apply(p.BytesPerSecond))))
            .ToList();
        _custom = new MenuChoice(CustomLabel, new AsyncRelayCommand(async () =>
        {
            if (await askForCustom(_current) is long chosen)
                await apply(chosen);
        }));
        Choices = [.. presets, _custom];
        Show(0);
    }

    private const string CustomLabel = "Custom…";

    public IReadOnlyList<MenuChoice> Choices { get; }

    /// <summary>Ticks the current limit.</summary>
    public void Show(long bytesPerSecond)
    {
        _current = bytesPerSecond;
        bool isPreset = false;
        for (int i = 0; i < SpeedLimitOption.Presets.Count; i++)
        {
            bool selected = SpeedLimitOption.Presets[i].BytesPerSecond == bytesPerSecond;
            Choices[i].IsSelected = selected;
            isPreset |= selected;
        }

        _custom.IsSelected = !isPreset;
        _custom.Label = isPreset ? CustomLabel : $"Custom ({SpeedLimitOption.For(bytesPerSecond).Label})…";
    }
}
