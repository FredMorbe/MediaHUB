namespace MediaCenter.Core;

/// <summary>Eine Tonspur oder ein Untertitel zur Auswahl am Handy; <c>Index</c> versteht nur die TV-App.</summary>
public sealed record TvRemoteTrack(int Index, string Label);

/// <summary>Was die TV-App gerade tut. Ohne Player (<c>Player</c> = false) gelten die übrigen Angaben nicht.</summary>
public sealed record TvRemoteState(
    bool Player = false, long? VideoId = null, string? Title = null, string? Detail = null, double Position = 0, double Duration = 0, bool Playing = false,
    bool HasNext = false, IReadOnlyList<TvRemoteTrack>? Audio = null, int? AudioSelected = null, IReadOnlyList<TvRemoteTrack>? Subtitles = null,
    int? SubtitleSelected = null, string? Error = null)
{
    private const int MaxTracks = 100;
    private const int MaxText = 500;

    /// <summary>Warum der Stand nicht angenommen wird; null, wenn er in Ordnung ist. Er kommt von außen und bleibt im Speicher.</summary>
    public string? Problem()
    {
        if (!double.IsFinite(Position) || Position < 0 || !double.IsFinite(Duration) || Duration < 0) return "Stelle und Dauer brauchen Sekunden ab 0.";
        if (Audio?.Count > MaxTracks || Subtitles?.Count > MaxTracks) return $"Höchstens {MaxTracks} Spuren.";
        var texts = new[] { Title, Detail, Error }.Concat((Audio ?? []).Concat(Subtitles ?? []).Select(t => t?.Label));
        return texts.Any(t => t?.Length > MaxText) || (Audio ?? []).Concat(Subtitles ?? []).Any(t => t?.Label is null) ? "Ein Text fehlt oder ist zu lang." : null;
    }
}

/// <summary>Ein Befehl vom Handy an die TV-App (docs\tv-api.md, „Fernbedienung“).</summary>
public sealed record TvRemoteCommand(string? Type, long? VideoId = null, double? Seconds = null, int? Index = null, string? Key = null)
{
    private static readonly string[] Keys = ["up", "down", "left", "right", "ok", "back"];

    /// <summary>Warum der Befehl nicht weitergegeben wird; null, wenn er vollständig ist.</summary>
    public string? Problem() => Type switch
    {
        "play" => VideoId is null ? "play braucht videoId." : null,
        "pause" or "resume" or "next" => null,
        "seek" => Seconds is { } s && double.IsFinite(s) && s >= 0 ? null : "seek braucht seconds ab 0.",
        "seekBy" => Seconds is { } d && double.IsFinite(d) ? null : "seekBy braucht seconds.",
        "audio" => Index is >= 0 ? null : "audio braucht index ab 0.",
        "subtitle" => Index is >= -1 ? null : "subtitle braucht index ab -1 (aus).",
        "key" => Keys.Contains(Key) ? null : $"key braucht eine Taste aus {string.Join(", ", Keys)}.",
        _ => $"Unbekannter Befehl „{Type}“.",
    };
}

/// <summary>Ein Fernseher, der gerade erreichbar ist.</summary>
public sealed record TvRemoteDevice(string Id, string Name, TvRemoteState State);

public enum TvRemoteSend { Sent, Unreachable, Full }

/// <summary>
/// Vermittelt zwischen Handy und TV-App. Die TV-App nimmt keine Verbindungen an: Sie meldet ihren Stand und hält eine wartende Anfrage offen,
/// deren Antwort die Befehle sind. Alles liegt nur im Speicher.
/// </summary>
public sealed class TvRemoteHub(Func<DateTime>? clock = null)
{
    public const int MaxDevices = 8;
    public const int MaxPending = 16;

    /// <summary>So lange hält der PC die Anfrage eines Fernsehers offen (kürzer als dessen Lese-Zeitlimit von 30 s).</summary>
    public static readonly TimeSpan PollWait = TimeSpan.FromSeconds(20);

    /// <summary>So lange nach dem letzten Zeichen gilt ein Fernseher als erreichbar.</summary>
    public static readonly TimeSpan Reachable = PollWait + TimeSpan.FromSeconds(5);

    /// <summary>Ein Befehl, den der Fernseher so lange nicht abholt, verfällt: Er soll nicht Minuten später ausgeführt werden.</summary>
    public static readonly TimeSpan CommandLife = TimeSpan.FromSeconds(10);

    private sealed class Device
    {
        public string Name = "";
        public TvRemoteState State = new();
        public DateTime LastSeen;
        public readonly List<(TvRemoteCommand Command, DateTime Sent)> Pending = new();
        public TaskCompletionSource? Waiter;
    }

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly Dictionary<string, Device> _devices = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Nimmt den Stand eines Fernsehers an. False, wenn schon zu viele andere angemeldet sind.</summary>
    public bool Report(string id, string name, TvRemoteState state)
    {
        lock (_gate)
        {
            Forget();
            if (!_devices.TryGetValue(id, out var device))
            {
                if (_devices.Count >= MaxDevices) return false;
                _devices[id] = device = new Device();
            }
            device.Name = name;
            device.State = state;
            device.LastSeen = _clock();
            return true;
        }
    }

    /// <summary>
    /// Wartet auf Befehle für den Fernseher; leer, wenn in <paramref name="wait"/> keiner kommt. Null, wenn der Fernseher sich noch nicht gemeldet hat.
    /// Eine neue Anfrage desselben Fernsehers löst die alte ab, damit eine liegengebliebene keine Befehle wegnimmt.
    /// </summary>
    public async Task<IReadOnlyList<TvRemoteCommand>?> WaitAsync(string id, TimeSpan wait, CancellationToken ct)
    {
        Device? device;
        TaskCompletionSource waiter;
        lock (_gate)
        {
            Forget();
            if (!_devices.TryGetValue(id, out device)) return null;
            device.LastSeen = _clock();
            device.Waiter?.TrySetResult();
            device.Waiter = null;
            var waiting = Take(device);
            if (waiting.Count > 0) return waiting;
            waiter = device.Waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            await waiter.Task.WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
            // Nichts gekommen: leere Antwort, die TV-App fragt gleich wieder.
        }

        lock (_gate)
        {
            if (device.Waiter != waiter) return Array.Empty<TvRemoteCommand>(); // abgelöst oder abgemeldet
            device.Waiter = null;
            return Take(device);
        }
    }

    public IReadOnlyList<TvRemoteDevice> Devices()
    {
        lock (_gate)
        {
            Forget();
            return _devices.Select(d => new TvRemoteDevice(d.Key, d.Value.Name, d.Value.State))
                .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();
        }
    }

    public TvRemoteSend Send(string id, TvRemoteCommand command)
    {
        lock (_gate)
        {
            Forget();
            if (!_devices.TryGetValue(id, out var device)) return TvRemoteSend.Unreachable;
            device.Pending.RemoveAll(p => _clock() - p.Sent > CommandLife);
            if (device.Pending.Count >= MaxPending) return TvRemoteSend.Full;
            device.Pending.Add((command, _clock()));
            device.Waiter?.TrySetResult();
            return TvRemoteSend.Sent;
        }
    }

    /// <summary>Die TV-App ist nicht mehr zu sehen: sofort aus der Liste.</summary>
    public void Leave(string id)
    {
        lock (_gate)
        {
            if (!_devices.Remove(id, out var device)) return;
            device.Waiter?.TrySetResult();
            device.Waiter = null;
        }
    }

    private void Forget()
    {
        var now = _clock();
        foreach (var id in _devices.Where(d => now - d.Value.LastSeen > Reachable).Select(d => d.Key).ToList()) _devices.Remove(id);
    }

    private List<TvRemoteCommand> Take(Device device)
    {
        var now = _clock();
        var commands = device.Pending.Where(p => now - p.Sent <= CommandLife).Select(p => p.Command).ToList();
        device.Pending.Clear();
        return commands;
    }
}
