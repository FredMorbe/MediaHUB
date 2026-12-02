using Microsoft.Win32;

namespace MediaCenter.App.Services;

/// <summary>
/// „Mit Windows starten“: ein Eintrag unter <c>HKCU\…\Run</c>, der die App mit <see cref="App.TrayArgument"/> unsichtbar im Infobereich startet.
/// Die Registrierung ist die einzige Quelle der Wahrheit; in den Einstellungen der App steht davon nichts.
/// </summary>
public static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "MediaCenter";

    private static string Command =>
        $"\"{Environment.ProcessPath ?? throw new InvalidOperationException("Der Pfad der laufenden Anwendung ist unbekannt.")}\" {App.TrayArgument}";

    /// <summary>An, wenn Windows genau diese Programmdatei startet; ein Eintrag auf einen alten Ordner zählt nicht.</summary>
    public static bool Enabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(Key);
            return string.Equals(run?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <exception cref="UnauthorizedAccessException">Eine Richtlinie sperrt den Eintrag.</exception>
    public static void Set(bool on)
    {
        using var run = Registry.CurrentUser.CreateSubKey(Key);
        if (on) run.SetValue(Name, Command);
        else run.DeleteValue(Name, throwOnMissingValue: false);
    }
}
