using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaCenter.Core;

/// <summary>Ein in Ollama installiertes Modell mit den Angaben, die der Nutzer im Modell-Fenster sieht.</summary>
/// <param name="DiskBytes">Größe der Modelldatei auf der Platte.</param>
/// <param name="TrainedContext">Längster Kontext, für den das Modell trainiert wurde (Token); null, wenn Ollama ihn nicht nennt.</param>
public sealed record OllamaModelInfo(
    string Name, long DiskBytes, string? Family, string? ParameterSize, string? Quantization, string? Format, int? TrainedContext,
    IReadOnlyList<string> Capabilities, DateTimeOffset? Modified);

/// <summary>Ein gerade in den Speicher geladenes Modell (<c>/api/ps</c>).</summary>
/// <param name="SizeBytes">Gesamtgröße im Speicher (Gewichte plus Kontext).</param>
/// <param name="VramBytes">Davon im Grafikspeicher.</param>
/// <param name="ContextLength">Kontext, mit dem es geladen wurde (Token).</param>
public sealed record OllamaLoadedModel(string Name, long SizeBytes, long VramBytes, int? ContextLength, DateTimeOffset? ExpiresAt)
{
    /// <summary>Anteil im Grafikspeicher in Prozent, auf ganze Zahlen gerundet; 0 bei leerem Modell.</summary>
    public int GpuPercent => SizeBytes <= 0 ? 0 : (int)Math.Round(100.0 * Math.Min(VramBytes, SizeBytes) / SizeBytes);
}

/// <summary>Eine NVIDIA-Grafikkarte laut <c>nvidia-smi</c>. Speicher in MiB.</summary>
public sealed record GpuInfo(string Name, string Driver, int TotalMiB, int UsedMiB, int FreeMiB, int? UtilizationPercent, int? TemperatureC, double? PowerWatts);

/// <summary>Antwort von <see cref="NvidiaSmi"/>: die Karten, oder der Grund, warum es keine Angaben gibt (<see cref="Problem"/>).</summary>
public sealed record GpuQuery(IReadOnlyList<GpuInfo> Gpus, string? Problem);

/// <summary>Fragt die NVIDIA-Treiberprogramme nach Grafikkarten und Speicher.</summary>
public static class NvidiaSmi
{
    private const string Fields = "name,driver_version,memory.total,memory.used,memory.free,utilization.gpu,temperature.gpu,power.draw";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Liest die CSV-Ausgabe von <c>--query-gpu=… --format=csv,noheader,nounits</c>; nicht lesbare Zeilen sind ein Fehler.</summary>
    public static IReadOnlyList<GpuInfo> Parse(string csv)
    {
        var result = new List<GpuInfo>();
        foreach (var line in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cells = line.Split(',', StringSplitOptions.TrimEntries);
            if (cells.Length != 8) throw new InvalidDataException($"Unerwartete Ausgabe von nvidia-smi: „{line}“.");

            int Required(int i) => int.TryParse(cells[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v : throw new InvalidDataException($"nvidia-smi lieferte „{cells[i]}“ statt einer Zahl ({Fields.Split(',')[i]}).");
            // „[N/A]“ meldet der Treiber für Werte, die die Karte nicht liefert (Leistung bei manchen Laptops).
            int? Optional(int i) => int.TryParse(cells[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
            double? power = double.TryParse(cells[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var watts) ? watts : null;

            result.Add(new GpuInfo(cells[0], cells[1], Required(2), Required(3), Required(4), Optional(5), Optional(6), power));
        }
        return result;
    }

    public static async Task<GpuQuery> QueryAsync(CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(Locate(), $"--query-gpu={Fields} --format=csv,noheader,nounits")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        Process process;
        try
        {
            process = Process.Start(psi)!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new GpuQuery(Array.Empty<GpuInfo>(), "nvidia-smi wurde nicht gefunden (keine NVIDIA-Karte oder kein Treiber).");
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                if (ct.IsCancellationRequested) throw;
                return new GpuQuery(Array.Empty<GpuInfo>(), $"nvidia-smi antwortete nicht innerhalb von {Timeout.TotalSeconds:0} Sekunden.");
            }
            if (process.ExitCode != 0) return new GpuQuery(Array.Empty<GpuInfo>(), $"nvidia-smi meldet einen Fehler: {(await error).Trim()}");

            var gpus = Parse(await output);
            return new GpuQuery(gpus, gpus.Count == 0 ? "nvidia-smi meldet keine Grafikkarte." : null);
        }
    }

    /// <summary>nvidia-smi liegt im PATH oder (bei neueren Treibern) in System32.</summary>
    private static string Locate()
    {
        var system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
        return File.Exists(system32) ? system32 : "nvidia-smi";
    }
}

/// <summary>Ein Rechengerät, das Ollama beim Start gefunden hat.</summary>
public sealed record DiscoveredDevice(string Library, string Description, string? TotalMemory, bool Integrated);

/// <summary>
/// Was Ollama beim Start über die Grafikkarten festgestellt hat. Ollama sucht nur einmal beim Start nach Grafikkarten; war die Karte dann nicht bereit
/// (z. B. beim Autostart gleich nach der Anmeldung an einem Laptop mit zwei Grafikchips), rechnet es bis zum nächsten Start auf der CPU.
/// </summary>
/// <param name="StartedAt">Zeitpunkt der Suche; null, wenn die Zeile keinen Zeitstempel hatte.</param>
public sealed record OllamaDiscovery(DateTimeOffset? StartedAt, IReadOnlyList<DiscoveredDevice> Devices)
{
    public bool FoundGpu => Devices.Any(d => !d.Library.Equals("cpu", StringComparison.OrdinalIgnoreCase) && !d.Integrated);

    public bool FoundNvidia => Devices.Any(d => d.Library.Equals("CUDA", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ob die Suche abgeschlossen ist: Ollama nennt dann mindestens ein Rechengerät (und sei es nur den Prozessor). Ollama antwortet schon einige
    /// Sekunden vorher; eine übersprungene integrierte Grafik allein ist noch kein Ergebnis.
    /// </summary>
    public bool IsComplete => Devices.Any(d => !d.Integrated);
}

/// <summary>Liest die GPU-Erkennung aus dem Log des Ollama-Servers.</summary>
public static partial class OllamaLog
{
    private const string SearchMarker = "discovering available GPUs";

    /// <summary>Wie viel vom Ende der Logdatei gelesen wird; die letzte Suche steht nach einem langen Lauf weiter vorn, aber nie vor dem letzten Start.</summary>
    private const int TailBytes = 2 * 1024 * 1024;

    public static string DefaultPath { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ollama", "server.log");

    [GeneratedRegex(@"^time=(?<time>\S+)")]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"library=(?<lib>\S+).*?description=(?:""(?<desc>[^""]*)""|(?<desc2>\S+))")]
    private static partial Regex DeviceRegex();

    [GeneratedRegex(@"total=""(?<total>[^""]+)""")]
    private static partial Regex TotalRegex();

    /// <summary>
    /// Die Geräte der letzten Suche im Log; null, wenn das Log nichts darüber enthält (Datei fehlt oder zu alt). Die Datei fehlt nur, wenn Ollama nie
    /// lief oder woanders protokolliert: das ist keine Meldung wert, die Anzeige sagt dann „unbekannt“.
    /// </summary>
    public static OllamaDiscovery? ReadLastDiscovery(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path)) return null;

        string text;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.Length > TailBytes) stream.Seek(-TailBytes, SeekOrigin.End);
            text = new StreamReader(stream, System.Text.Encoding.UTF8).ReadToEnd();
        }
        return ParseLastDiscovery(text);
    }

    public static OllamaDiscovery? ParseLastDiscovery(string log)
    {
        var lines = log.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var start = lines.FindLastIndex(l => l.Contains(SearchMarker, StringComparison.Ordinal));
        if (start < 0) return null;

        var devices = new List<DiscoveredDevice>();
        foreach (var line in lines.Skip(start + 1))
        {
            // Die nächste Suche (neuer Start) beendet den Abschnitt; da es die letzte ist, kommt sie hier nicht mehr vor.
            var integrated = line.Contains("dropping integrated GPU", StringComparison.Ordinal);
            if (!integrated && !line.Contains("msg=\"inference compute\"", StringComparison.Ordinal)) continue;

            var match = DeviceRegex().Match(line);
            if (!match.Success) continue;

            var description = match.Groups["desc"].Success ? match.Groups["desc"].Value : match.Groups["desc2"].Value;
            var total = TotalRegex().Match(line) is { Success: true } t ? t.Groups["total"].Value : null;
            devices.Add(new DiscoveredDevice(match.Groups["lib"].Value, description, total, integrated));
        }

        DateTimeOffset? at = TimeRegex().Match(lines[start]) is { Success: true } m
            && DateTimeOffset.TryParse(m.Groups["time"].Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
        return new OllamaDiscovery(at, devices);
    }
}

public enum DiagnosisLevel
{
    Good,
    Info,
    Warning,
}

/// <param name="CanRestart">Ein Neustart von Ollama behebt das Problem wahrscheinlich.</param>
public sealed record Diagnosis(DiagnosisLevel Level, string Text, bool CanRestart = false);

/// <summary>Bewertet, ob das Übersetzungsmodell die Grafikkarte nutzt, und nennt sonst den wahrscheinlichen Grund.</summary>
public static class OllamaDiagnosis
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    /// <summary>MiB als „23,6“ GB (1 GB = 1024 MiB), wie nvidia-smi und Ollama rechnen; die Texte sind deutsch, also auch das Komma.</summary>
    private static string Gb(double mib) => (mib / 1024.0).ToString("0.#", German);

    /// <param name="loaded">Das Modell, wie es gerade im Speicher liegt; null, wenn es nicht geladen ist.</param>
    /// <param name="model">Installierte Modelldatei (für den Platzbedarf); null, wenn unbekannt.</param>
    /// <param name="gpus">Karten laut nvidia-smi; leer, wenn es keine gibt oder nvidia-smi fehlt.</param>
    /// <param name="discovery">Was Ollama beim Start gefunden hat; null, wenn unbekannt.</param>
    public static IReadOnlyList<Diagnosis> Evaluate(OllamaLoadedModel? loaded, OllamaModelInfo? model, IReadOnlyList<GpuInfo> gpus, OllamaDiscovery? discovery)
    {
        var result = new List<Diagnosis>();
        var gpu = gpus.OrderByDescending(g => g.TotalMiB).FirstOrDefault();
        var ollamaSawNoNvidia = discovery is { IsComplete: true, FoundNvidia: false };

        if (loaded is null)
        {
            result.Add(new Diagnosis(DiagnosisLevel.Info, "Das Modell ist gerade nicht geladen. Es wird bei der ersten Übersetzung geladen; danach zeigt dieses Fenster, wo es läuft."));
            if (gpu is not null && ollamaSawNoNvidia)
            {
                result.Add(new Diagnosis(DiagnosisLevel.Warning,
                    $"Ollama hat die Grafikkarte „{gpu.Name}“ beim Start nicht gefunden und wird auf dem Prozessor rechnen, obwohl sie jetzt bereit ist. Ollama neu starten, dann findet es sie.", CanRestart: true));
            }
            return result;
        }

        var percent = loaded.GpuPercent;
        if (percent >= 98)
        {
            result.Add(new Diagnosis(DiagnosisLevel.Good, "Das Modell läuft vollständig auf der Grafikkarte."));
            return result;
        }

        var needMiB = (int)(loaded.SizeBytes / (1024 * 1024));
        if (percent == 0)
        {
            if (gpu is null)
            {
                result.Add(new Diagnosis(DiagnosisLevel.Warning, "Das Modell läuft auf dem Prozessor, und es ist keine NVIDIA-Karte zu sehen. Ohne Grafikkarte dauert ein Film über eine Stunde."));
            }
            else if (ollamaSawNoNvidia)
            {
                result.Add(new Diagnosis(DiagnosisLevel.Warning,
                    $"Das Modell läuft auf dem Prozessor, obwohl die Grafikkarte „{gpu.Name}“ da ist ({Gb(gpu.FreeMiB)} GB frei). Ollama sucht nur beim eigenen Start nach Grafikkarten und hat sie dort nicht gefunden, " +
                    "meist weil es gleich nach der Anmeldung startete, bevor die Karte bereit war. Ollama neu starten, dann ist sie wieder dabei.", CanRestart: true));
            }
            else if (gpu.FreeMiB < needMiB)
            {
                result.Add(new Diagnosis(DiagnosisLevel.Warning,
                    $"Das Modell läuft auf dem Prozessor: Es braucht {Gb(needMiB)} GB, auf der Grafikkarte sind aber nur {Gb(gpu.FreeMiB)} GB frei ({Gb(gpu.UsedMiB)} GB belegt). " +
                    "Andere Programme (Spiele, Browser, Videoplayer) schließen oder ein kleineres Modell wählen."));
            }
            else
            {
                result.Add(new Diagnosis(DiagnosisLevel.Warning,
                    "Das Modell läuft auf dem Prozessor, obwohl Platz auf der Grafikkarte wäre. Ollama neu starten; hilft das nicht, steht der Grund im Log von Ollama (Einstellungen → Übersetzung → „Modell und Grafikkarte“).", CanRestart: true));
            }
            return result;
        }

        result.Add(new Diagnosis(DiagnosisLevel.Warning,
            $"Das Modell liegt nur zu {percent} % auf der Grafikkarte, der Rest rechnet auf dem Prozessor. Das ist deutlich langsamer. " +
            (gpu is null ? "" : $"Für das ganze Modell fehlen etwa {Gb(Math.Max(0, needMiB - loaded.VramBytes / (1024 * 1024) - gpu.FreeMiB))} GB; ") +
            "andere Programme schließen oder ein kleineres Modell wählen."));
        return result;
    }
}
