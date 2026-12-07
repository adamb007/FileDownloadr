using Avalonia.Controls;

namespace FileDownloadr.App.Views;

/// <summary>
/// Asks the user to confirm something, or to choose between a few answers. Closes with the index of the answer
/// chosen, or -1 for Cancel, which is the default (null if the window is closed some other way).
/// </summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow() => InitializeComponent();

    public ConfirmWindow(string title, string message, params IReadOnlyList<string> choices)
        : this()
    {
        Title = title;
        MessageText.Text = message;
        for (int i = 0; i <= choices.Count; i++)
        {
            int index = i < choices.Count ? i : -1;
            var button = new Button
            {
                Content = index >= 0 ? choices[i] : "Cancel",
                IsCancel = index < 0,
                IsDefault = index < 0,
            };
            if (index == 0)
                button.Classes.Add("accent");
            button.Click += (_, _) => Close(index);
            Buttons.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto) { SharedSizeGroup = "Answer" });
            Grid.SetColumn(button, i);
            Buttons.Children.Add(button);
        }
    }
}
