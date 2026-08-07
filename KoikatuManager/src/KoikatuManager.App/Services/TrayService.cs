using System.Drawing;
using Forms = System.Windows.Forms;

namespace KoikatuManager.App.Services;

public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Icon? _applicationIcon;

    public TrayService(Action showWindow, Action openReport, Action exit)
    {
        _menu = new Forms.ContextMenuStrip();
        var showItem = _menu.Items.Add(
            "打开管理器",
            null,
            (_, _) => showWindow());
        showItem.Font = new Font(showItem.Font, FontStyle.Bold);
        _menu.Items.Add("查看本次报告", null, (_, _) => openReport());
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("退出", null, (_, _) => exit());

        _applicationIcon = Environment.ProcessPath is { } executable
            ? Icon.ExtractAssociatedIcon(executable)
            : null;

        _icon = new Forms.NotifyIcon
        {
            Text = "Koikatu 一站式管理器",
            Icon = _applicationIcon ?? SystemIcons.Shield,
            Visible = true,
            ContextMenuStrip = _menu
        };
        _icon.DoubleClick += (_, _) => showWindow();
        _icon.MouseClick += (_, eventArgs) =>
        {
            if (eventArgs.Button == Forms.MouseButtons.Left)
            {
                showWindow();
            }
        };
    }

    public void Notify(string message)
    {
        _icon.BalloonTipTitle = "Koikatu 一站式管理器";
        _icon.BalloonTipText = message;
        _icon.BalloonTipIcon = Forms.ToolTipIcon.Info;
        _icon.ShowBalloonTip(3500);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _applicationIcon?.Dispose();
    }
}
