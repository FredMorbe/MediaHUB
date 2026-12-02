using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MediaCenter.Core;

/// <summary>Was der PC auf eine Suche im Heimnetz antwortet. Die Adresse steht nicht darin: der Fernseher nimmt den Absender der Antwort.</summary>
/// <param name="Api">Version der TV-Schnittstelle (<see cref="DiscoveryResponder.ApiVersion"/>).</param>
/// <param name="Id">Bleibende Kennung des Servers: so erkennt der Fernseher seinen PC auch unter einer neuen Adresse wieder.</param>
/// <param name="Port">TCP-Anschluss des Heimnetz-Servers (HTTP).</param>
public sealed record DiscoveryAnswer(string App, int Api, string Id, string Name, int Port, string Version);

/// <summary>
/// Lässt die Fernseh-App den PC finden: Sie schickt <see cref="Question"/> als UDP-Rundruf an Anschluss <see cref="DefaultPort"/>, der PC antwortet
/// dem Absender mit <see cref="DiscoveryAnswer"/> (JSON). Beantwortet werden nur genau diese Frage und nur Absender aus privaten Netzen;
/// die Antwort enthält keine PIN und nichts aus der Bibliothek.
/// </summary>
public sealed class DiscoveryResponder : IAsyncDisposable
{
    public const int DefaultPort = 8485;
    public const int ApiVersion = 1;
    public const string Question = "MEDIACENTER?1";

    private static readonly byte[] QuestionBytes = Encoding.ASCII.GetBytes(Question);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private DiscoveryResponder(UdpClient udp, byte[] answer, Action<Exception> failed)
    {
        _udp = udp;
        Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        _loop = Task.Run(() => RunAsync(answer, failed));
    }

    /// <summary>Der tatsächlich belegte UDP-Anschluss (bei <c>port: 0</c> ein freier).</summary>
    public int Port { get; }

    /// <param name="bindTo">Alle Adressen fürs Heimnetz; Loopback, wenn der Server nur für diesen PC da ist.</param>
    /// <param name="failed">Die Suche ist ausgefallen (Netzwerkfehler); der Server selbst läuft weiter.</param>
    /// <exception cref="SocketException">Der UDP-Anschluss ist belegt oder gesperrt.</exception>
    public static DiscoveryResponder Start(IPAddress bindTo, int port, DiscoveryAnswer answer, Action<Exception> failed) =>
        new(new UdpClient(new IPEndPoint(bindTo, port)), JsonSerializer.SerializeToUtf8Bytes(answer, Json), failed);

    private async Task RunAsync(byte[] answer, Action<Exception> failed)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var request = await _udp.ReceiveAsync(_stop.Token);
                if (!request.Buffer.AsSpan().SequenceEqual(QuestionBytes) || !IsHomeNetwork(request.RemoteEndPoint.Address)) continue;
                await _udp.SendAsync(answer, request.RemoteEndPoint, _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.HostUnreachable or SocketError.NetworkUnreachable)
            {
                // Windows meldet so, dass ein früherer Empfänger nicht mehr da war: die Suche läuft weiter.
            }
            catch (SocketException ex)
            {
                failed(ex);
                return;
            }
        }
    }

    /// <summary>Loopback, die privaten IPv4-Bereiche und Link-Local.</summary>
    public static bool IsHomeNetwork(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;

        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _udp.Dispose();
        _stop.Dispose();
    }
}
