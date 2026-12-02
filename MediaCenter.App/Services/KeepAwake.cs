using System.ComponentModel;
using System.Runtime.InteropServices;

namespace MediaCenter.App.Services;

/// <summary>
/// Hält den PC vom automatischen Standby ab, solange <see cref="Set"/> an ist (der Bildschirm darf ausgehen). Windows nennt den Grund unter
/// <c>powercfg /requests</c>. Gegen „Energie sparen“ im Startmenü oder den Netzschalter hilft das nicht, und soll es auch nicht.
/// </summary>
public sealed class KeepAwake : IDisposable
{
    private const uint SimpleString = 1;
    private const int SystemRequired = 1;
    private static readonly IntPtr Invalid = new(-1);

    private readonly object _gate = new();
    private IntPtr _request;
    private bool _on;
    private bool _disposed;

    /// <exception cref="Win32Exception">Windows lehnt die Anforderung ab.</exception>
    public void Set(bool on)
    {
        lock (_gate)
        {
            if (_disposed || on == _on) return;

            if (_request == IntPtr.Zero)
            {
                var context = new ReasonContext { Version = 0, Flags = SimpleString, Reason = "Yunamii Cinema streamt an ein Gerät im Heimnetz." };
                var created = PowerCreateRequest(ref context);
                if (created == Invalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                _request = created;
            }
            if (!(on ? PowerSetRequest(_request, SystemRequired) : PowerClearRequest(_request, SystemRequired))) throw new Win32Exception(Marshal.GetLastWin32Error());
            _on = on;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_request != IntPtr.Zero) CloseHandle(_request); // gibt auch eine offene Anforderung frei
            _request = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string Reason;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
