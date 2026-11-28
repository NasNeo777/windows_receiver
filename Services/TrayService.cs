using System.Drawing;
using System.Windows.Forms;

namespace Ant.MobileCamera.Receiver.Services;

public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu = new();
    private readonly Icon? _applicationIcon;

    public TrayService(Action show, Action hide, Action exit)
    {
        _menu.Items.Add("显示主窗口", null, (_, _) => show());
        _menu.Items.Add("后台运行", null, (_, _) => hide());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("退出 Ant Camera", null, (_, _) => exit());
        _applicationIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        _icon = new NotifyIcon
        {
            Icon = _applicationIcon ?? SystemIcons.Application,
            Text = "Ant Camera · 后台运行",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => show();
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _applicationIcon?.Dispose();
    }
}
