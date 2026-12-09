using System.Windows;
using PingMeNow.Core;
using WinForms = System.Windows.Forms;

namespace PingMeNow;

/// <summary>The notification-area icon: alert pop-ups, quick restore and exit.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;

    public TrayIcon(MainWindow window)
    {
        System.Drawing.Icon? icon = null;
        try
        {
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
            if (stream is not null) icon = new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize);
        }
        catch (Exception)
        {
        }

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open " + AppInfo.ProductName, null, (_, _) => window.RestoreFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => window.ExitApplication());

        _icon = new WinForms.NotifyIcon
        {
            Icon = icon ?? System.Drawing.SystemIcons.Application,
            Text = AppInfo.ProductName,
            Visible = true,
            ContextMenuStrip = menu,
        };
        _icon.DoubleClick += (_, _) => window.RestoreFromTray();
        _icon.BalloonTipClicked += (_, _) => window.RestoreFromTray();
    }

    public void ShowNotification(string title, string text, bool warning)
    {
        if (Services.Quiet) return;
        try
        {
            _icon.ShowBalloonTip(8000, title, text.Length > 240 ? text[..240] + "…" : text, warning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info);
        }
        catch (Exception)
        {
            // notifications can be disabled by policy; alerts are still logged
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
