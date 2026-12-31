using System.Windows.Forms;

namespace AtsEncoder.App;

/// <summary>
/// "Queue finished" notification. Without package identity this uses a notification-area icon, which Windows 10
/// and 11 show as a toast. The MSIX build switches to AppNotificationManager.
/// </summary>
public sealed class Notifier : IDisposable
{
    NotifyIcon? _icon;
    public event Action? Clicked;

    public void Show(string title, string text)
    {
        _icon ??= Create();
        _icon.Visible = true;
        _icon.ShowBalloonTip(10_000, title, text, ToolTipIcon.None);
    }

    NotifyIcon Create()
    {
        var icon = new NotifyIcon
        {
            Text = "ATS Encoder",
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
        };
        icon.BalloonTipClicked += (_, _) => { Clicked?.Invoke(); icon.Visible = false; };
        icon.BalloonTipClosed += (_, _) => icon.Visible = false;
        icon.Click += (_, _) => { Clicked?.Invoke(); icon.Visible = false; };
        return icon;
    }

    public void Dispose()
    {
        if (_icon is null) return;
        _icon.Visible = false;
        _icon.Dispose();
        _icon = null;
    }
}
