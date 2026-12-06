#if WINDOWS
using System.Globalization;
using System.Security;
using System.Text;
using Microsoft.Win32;
using Windows.UI.Notifications;
using XmlDocument = Windows.Data.Xml.Dom.XmlDocument;

namespace FileDownloadr.App.Platform.Windows;

/// <summary>
/// Windows toast notifications for an app that isn't packaged: the app's name and icon are registered under
/// <c>HKCU\Software\Classes\AppUserModelId</c>, which is what the toast shows. Clicks are handled while the app is
/// running; after it has closed, clicking a toast in the notification centre does nothing.
/// </summary>
internal sealed class WindowsNotifications(Action<Action> postToUi, string? iconPath) : INotifications
{
    public const string AppId = "FileDownloadr";

    private readonly Lock _gate = new();
    private readonly Queue<ToastNotification> _recent = new(); // Kept so their click handlers stay alive.
    private ToastNotifier? _notifier;
    private bool _unavailable;

    public bool IsSupported => true;

    public void Show(AppNotification notification)
    {
        try
        {
            if (GetNotifier() is not { } notifier)
                return;

            var xml = new XmlDocument();
            xml.LoadXml(ToastXml(notification));
            var toast = new ToastNotification(xml);
            toast.Activated += (_, args) =>
            {
                string arguments = (args as ToastActivatedEventArgs)?.Arguments ?? "";
                postToUi(() => OnActivated(notification, arguments));
            };
            lock (_gate)
            {
                _recent.Enqueue(toast);
                while (_recent.Count > 20)
                    _recent.Dequeue();
            }

            notifier.Show(toast);
        }
#pragma warning disable CA1031 // Windows reports problems as assorted exception types; a notification is never worth a crash.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>The toast's XML: the title, the message, and a button for each action.</summary>
    internal static string ToastXml(AppNotification notification)
    {
        var xml = new StringBuilder();
        xml.Append("<toast launch=\"open\"><visual><binding template=\"ToastGeneric\">");
        xml.Append(CultureInfo.InvariantCulture, $"<text>{Escape(notification.Title)}</text>");
        xml.Append(CultureInfo.InvariantCulture, $"<text>{Escape(notification.Message)}</text>");
        xml.Append("</binding></visual>");
        if (notification.Buttons.Count > 0)
        {
            xml.Append("<actions>");
            for (int i = 0; i < notification.Buttons.Count; i++)
            {
                xml.Append(CultureInfo.InvariantCulture,
                    $"<action content=\"{Escape(notification.Buttons[i].Label)}\" arguments=\"button:{i}\" activationType=\"foreground\" />");
            }

            xml.Append("</actions>");
        }

        xml.Append("</toast>");
        return xml.ToString();
    }

    /// <summary>Runs what a click on the toast (<c>open</c>) or one of its buttons (<c>button:N</c>) asks for.</summary>
    internal static void OnActivated(AppNotification notification, string arguments)
    {
        if (arguments.StartsWith("button:", StringComparison.Ordinal)
            && int.TryParse(arguments.AsSpan("button:".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && index < notification.Buttons.Count)
        {
            notification.Buttons[index].Clicked();
        }
        else
        {
            notification.Clicked?.Invoke();
        }
    }

    private static string Escape(string text) => SecurityElement.Escape(text);

    private ToastNotifier? GetNotifier()
    {
        lock (_gate)
        {
            if (_notifier is null && !_unavailable)
            {
                try
                {
                    Register();
                    _notifier = ToastNotificationManager.CreateToastNotifier(AppId);
                }
#pragma warning disable CA1031 // See Show.
                catch (Exception)
#pragma warning restore CA1031
                {
                    _unavailable = true;
                }
            }

            return _notifier;
        }
    }

    private void Register()
    {
        using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}", writable: true);
        key.SetValue("DisplayName", "FileDownloadr");
        if (iconPath is not null && File.Exists(iconPath))
            key.SetValue("IconUri", iconPath);
    }
}
#endif
