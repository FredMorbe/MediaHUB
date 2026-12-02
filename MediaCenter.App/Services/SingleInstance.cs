using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MediaCenter.App.Services;

/// <summary>
/// Es läuft nur eine App je Datenordner: Sie liegt vielleicht unsichtbar im Infobereich, ein zweiter Start holt sie nach vorn, statt Datenbank
/// und Anschluss ein zweites Mal zu öffnen. Tests mit eigenem <c>MEDIACENTER_DATA</c> laufen daneben.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle _signal;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(EventWaitHandle signal) => _signal = signal;

    /// <returns>null, wenn schon eine Instanz läuft.</returns>
    public static SingleInstance? TryAcquire(string dataDirectory)
    {
        var handle = new EventWaitHandle(false, EventResetMode.AutoReset, NameOf(dataDirectory), out var created);
        if (created) return new SingleInstance(handle);
        handle.Dispose();
        return null;
    }

    /// <summary>Bittet die laufende Instanz, ihr Fenster zu zeigen.</summary>
    public static void RequestShow(string dataDirectory)
    {
        AllowSetForegroundWindow(-1); // nur der gerade gestartete Prozess darf das Vordergrundrecht weitergeben
        if (!EventWaitHandle.TryOpenExisting(NameOf(dataDirectory), out var handle)) return; // sie hat sich eben beendet
        using (handle) handle.Set();
    }

    /// <param name="show">Läuft auf einem Hintergrund-Thread.</param>
    public void Listen(Action show) => _wait = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _signal.Dispose();
    }

    private static string NameOf(string dataDirectory)
    {
        var path = System.IO.Path.GetFullPath(dataDirectory).TrimEnd('\\', '/').ToUpperInvariant();
        return @"Local\MediaCenter-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..16];
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
