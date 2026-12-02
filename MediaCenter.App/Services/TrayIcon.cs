using System.Windows;
using Forms = System.Windows.Forms;

namespace MediaCenter.App.Services;

/// <summary>Das Symbol im Infobereich, während die App für den Fernseher bereitsteht: Klick öffnet das Fenster, Rechtsklick bietet auch „Beenden“.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly System.Drawing.Icon _image;
    private readonly Forms.ContextMenuStrip _menu = new();

    public TrayIcon(Action open, Action quit)
    {
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))
            ?? throw new InvalidOperationException("Das Symbol der App fehlt.");
        using (resource.Stream) _image = new System.Drawing.Icon(resource.Stream, Forms.SystemInformation.SmallIconSize);

        var openItem = new Forms.ToolStripMenuItem("Yunamii Cinema öffnen", null, (_, _) => open());
        openItem.Font = new System.Drawing.Font(openItem.Font, System.Drawing.FontStyle.Bold);
        _menu.Items.Add(openItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(new Forms.ToolStripMenuItem("Beenden", null, (_, _) => quit()));

        _icon = new Forms.NotifyIcon { Icon = _image, Text = "Yunamii Cinema – bereit für den Fernseher", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) open();
        };
    }

    public void ShowHint(string text) => _icon.ShowBalloonTip(8000, "Yunamii Cinema", text, Forms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false; // sonst bleibt ein totes Symbol stehen, bis die Maus darüberfährt
        _icon.Dispose();
        _menu.Dispose();
        _image.Dispose();
    }
}
