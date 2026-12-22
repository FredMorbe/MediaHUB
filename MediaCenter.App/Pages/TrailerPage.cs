using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MediaCenter.App.Controls;
using MediaCenter.App.Services;
using MediaCenter.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaCenter.App.Pages;

/// <summary>
/// Der Trailer im eingebetteten YouTube-Player (WebView2), als Fenster über der Seite. YouTube spielt eingebettet nur mit einem
/// Referrer (sonst „Fehler 153“): der Player steckt darum in einer kleinen eigenen Seite, die die App selbst beantwortet.
/// Erst das Öffnen dieses Fensters schickt etwas an YouTube; das Schließen beendet Bild und Ton.
/// </summary>
public sealed class TrailerPage : UserControl
{
    /// <summary>Adresse der eigenen Seite. Die Domain „.example“ gibt es nicht; die Anfrage verlässt den Rechner nie.</summary>
    private const string Host = "https://trailer.yunamii.example/";

    private readonly IShell _shell;
    private readonly string _key;
    private readonly WebView2 _web = new() { DefaultBackgroundColor = System.Drawing.Color.Black };
    private readonly TextBlock _status = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private bool _closed;

    public TrailerPage(IShell shell, string key)
    {
        _shell = shell;
        _key = Uri.EscapeDataString(key);

        var external = PageParts.Compact(PageParts.Button("Bei YouTube öffnen", "GhostButton", (_, _) => OpenExternal($"https://www.youtube.com/watch?v={_key}"), new Thickness(10, 0, 0, 0)));
        AutomationProperties.SetName(external, "Bei YouTube öffnen");

        _status.SetResourceReference(StyleProperty, "MutedText");
        _status.Text = "Der Trailer kommt von YouTube.";

        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(external, Dock.Right);
        bar.Children.Add(external);
        bar.Children.Add(_status);

        var layout = new DockPanel { Margin = new Thickness(22, 16, 22, 22) };
        DockPanel.SetDock(bar, Dock.Top);
        layout.Children.Add(bar);
        layout.Children.Add(_web);
        Content = layout;

        Loaded += async (_, _) => await StartAsync();
        Unloaded += (_, _) =>
        {
            _closed = true;
            _web.Dispose();
        };
    }

    public static void Show(IShell shell, TitleRow title, string key)
    {
        _ = shell.Services.Audio.PauseAsync(); // sonst liefe die Musik unter dem Trailer weiter
        shell.OpenModal("Trailer", title.Name, new TrailerPage(shell, key), ModalSize.Browser, scroll: false);
    }

    private async Task StartAsync()
    {
        try
        {
            // Eigener Ordner: die Startoption gilt nur hier, und zwei Umgebungen mit verschiedenen Optionen dürfen sich keinen teilen.
            var environment = await CoreWebView2Environment.CreateAsync(
                userDataFolder: Path.Combine(AppSettings.DataDirectory, "webview-trailer"),
                options: new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));
            await _web.EnsureCoreWebView2Async(environment);
        }
        catch (Exception ex) when (ex is WebView2RuntimeNotFoundException or InvalidOperationException or COMException or IOException)
        {
            if (_closed) return; // während des Starts geschlossen
            _web.Visibility = Visibility.Collapsed;
            _status.Text = $"Der eingebettete Player lässt sich nicht starten: {ex.Message} (Benötigt wird die „Microsoft Edge WebView2-Laufzeit“.)";
            return;
        }
        if (_closed) return;

        var core = _web.CoreWebView2;
        core.AddWebResourceRequestedFilter(Host + "*", CoreWebView2WebResourceContext.Document);
        core.WebResourceRequested += (_, e) =>
        {
            var page = new MemoryStream(Encoding.UTF8.GetBytes(PlayerHtml));
            e.Response = core.Environment.CreateWebResourceResponse(page, 200, "OK", "Content-Type: text/html; charset=utf-8");
        };
        // Links im Player (Titel, YouTube-Logo) öffnen im Standardbrowser statt in einem zweiten Fenster der App.
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenExternal(e.Uri);
        };
        core.Navigate(Host);
    }

    private string PlayerHtml => $$"""
        <!DOCTYPE html>
        <meta charset="utf-8">
        <meta name="referrer" content="strict-origin-when-cross-origin">
        <style>html,body{margin:0;height:100%;background:#000;overflow:hidden}iframe{border:0;width:100%;height:100%}</style>
        <iframe src="https://www.youtube-nocookie.com/embed/{{_key}}?autoplay=1&rel=0&fs=0&hl=de" allow="autoplay; encrypted-media"></iframe>
        """;

    private void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            _shell.CloseModal(); // der Trailer soll nicht doppelt laufen
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // Die Meldungen der App liegen unter dem Browser, darum steht der Fehler in der Leiste.
            _status.Text = $"Der Browser lässt sich nicht öffnen: {ex.Message}";
        }
    }
}
