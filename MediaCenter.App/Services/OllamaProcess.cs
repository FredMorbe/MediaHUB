using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using MediaCenter.Core;

namespace MediaCenter.App.Services;

/// <summary>
/// Startet das lokale Ollama neu. Gebraucht, weil Ollama nur beim eigenen Start nach Grafikkarten sucht: War die Karte beim Start (Autostart nach der
/// Anmeldung) nicht bereit, rechnet es bis zum nächsten Start auf dem Prozessor.
/// </summary>
public static class OllamaProcess
{
    /// <summary>Wie lange nach dem Start auf die Antwort gewartet wird; die Suche nach Grafikkarten allein dauert bis zu 20 Sekunden.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(90);

    private const string TrayName = "ollama app";
    private const string ServerName = "ollama";

    /// <summary>Nur ein Ollama auf diesem Rechner lässt sich neu starten.</summary>
    public static bool CanRestart(Uri url) => url.IsLoopback;

    /// <exception cref="InvalidOperationException">Ollama ließ sich nicht beenden, nicht finden oder antwortet nach dem Start nicht.</exception>
    public static async Task RestartAsync(OllamaClient client, CancellationToken ct = default)
    {
        if (!CanRestart(client.BaseUrl)) throw new InvalidOperationException($"Ollama läuft nicht auf diesem Rechner ({client.BaseUrl}); ein Neustart ist nur lokal möglich.");

        var tray = Process.GetProcessesByName(TrayName);
        var servers = Process.GetProcessesByName(ServerName);
        // Die Startdatei merken, bevor die Prozesse weg sind: die Tray-App startet den Server selbst wieder.
        var launch = PathOf(tray) ?? DefaultTrayPath()
            ?? throw new InvalidOperationException("Die Ollama-App wurde nicht gefunden (weder laufend noch unter %LOCALAPPDATA%\\Programs\\Ollama).");

        // Zuerst die Tray-App, sonst startet sie den beendeten Server sofort neu, während er noch nicht ganz weg ist.
        Stop(tray);
        Stop(servers);

        try
        {
            Process.Start(new ProcessStartInfo(launch) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(launch)! })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException($"Ollama ließ sich nicht starten ({launch}): {ex.Message}", ex);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(StartTimeout);
        try
        {
            while (true)
            {
                try
                {
                    await client.GetVersionAsync(timeout.Token);
                    return;
                }
                catch (OllamaException)
                {
                    // Der Server startet noch; nach der Wartezeit bricht die Schleife ab.
                    await Task.Delay(1000, timeout.Token);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Ollama antwortet {StartTimeout.TotalSeconds:0} Sekunden nach dem Start noch nicht. Bitte in der Taskleiste nachsehen.");
        }
    }

    private static string? PathOf(Process[] processes)
    {
        foreach (var process in processes)
        {
            try
            {
                if (process.MainModule?.FileName is { Length: > 0 } path) return path;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                // Zugriff verweigert oder schon beendet: der nächste Prozess oder der Standardpfad
            }
        }
        return null;
    }

    private static string? DefaultTrayPath()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama", "ollama app.exe");
        return File.Exists(path) ? path : null;
    }

    private static void Stop(Process[] processes)
    {
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    if (process.HasExited) continue;
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(15000)) throw new InvalidOperationException($"Ollama (Prozess {process.Id}) lässt sich nicht beenden.");
                }
                catch (Win32Exception ex)
                {
                    throw new InvalidOperationException($"Ollama (Prozess {process.Id}) lässt sich nicht beenden: {ex.Message}", ex);
                }
            }
        }
    }
}
