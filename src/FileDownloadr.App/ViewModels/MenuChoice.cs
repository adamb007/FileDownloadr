using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;

namespace FileDownloadr.App.ViewModels;

/// <summary>One entry in a drop-down menu of choices, ticked when it's the current one.</summary>
public sealed partial class MenuChoice(string label, ICommand command) : ObservableObject
{
    [ObservableProperty]
    public partial string Label { get; set; } = label;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public ICommand Command { get; } = command;

    public override string ToString() => Label;
}
