using System.ComponentModel;
using System.Windows;
using MediaCenter.App.Services;

namespace MediaCenter.App;

// Infobereich: Solange der Heimnetz-Server läuft und „Beim Schließen: In den Infobereich“ gewählt ist, versteckt Schließen nur das Fenster;
// die App bleibt für den Fernseher erreichbar. Ohne Symbol im Infobereich ist das Fenster nie unsichtbar.
public partial class MainWindow
{
    private TrayIcon? _tray;

    /// <summary>Ein Gerät im Heimnetz hat den Fortschritt geändert; die offene Seite zeigt ihn beim nächsten Nach-vorn-Holen.</summary>
    private bool _remoteChanged;

    private bool TrayWanted => Services.Settings is { HomeServer: true, CloseToTray: true } && Services.Remote?.Running == true;

    private void InitTray()
    {
        Services.HomeServerChanged += UpdateTray;
        Activated += (_, _) =>
        {
            // Nicht unter einem Fenster oder Video die Seite neu bauen.
            if (!_remoteChanged || PlayerActive || Modal.IsOpen || Dialog.IsOpen) return;
            _remoteChanged = false;
            ReloadView();
        };
        Closed += (_, _) => _tray?.Dispose();
    }

    /// <summary>
    /// Start mit Windows: Server und Bibliothek laufen an, das Fenster erscheint erst auf Wunsch. Fehler gehen wie beim sichtbaren Start an
    /// die Fehlermeldung der App.
    /// </summary>
    public async void StartHidden()
    {
        await BootAsync();
        if (_tray is null) ShowFromTray(); // Server nicht gestartet: sichtbar bleiben, die Meldung steht im Fenster
    }

    private void UpdateTray()
    {
        if (TrayWanted)
        {
            _tray ??= new TrayIcon(ShowFromTray, App.Quit);
            return;
        }
        if (_tray is null) return;
        _tray.Dispose();
        _tray = null;
        if (!IsVisible) ShowFromTray();
    }

    public void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(this);
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || App.IsExiting || _tray is null) return;

        e.Cancel = true;
        HideToTray();
    }

    private async void HideToTray()
    {
        try
        {
            // Ein Video liefe unsichtbar weiter: erst den Player schließen (die Stelle wird gemerkt). Musik spielt weiter.
            if (PlayerActive) await ExitPlayerAsync();
            if (PlayerActive) return; // der Player will offen bleiben (laufendes Einbetten) und sagt das selbst
            Hide();
            if (Services.Settings.TrayHintShown || _tray is null) return;
            _tray.ShowHint("Läuft im Infobereich weiter, damit der Fernseher den PC erreicht. Beenden: Rechtsklick auf das Symbol.");
            Services.Settings.TrayHintShown = true;
            Services.Settings.Save();
        }
        catch (Exception ex)
        {
            ErrorLog.Write("In den Infobereich", ex);
            ShowMessage($"Das Fenster ließ sich nicht in den Infobereich legen: {ex.Message}", isError: true);
        }
    }
}
