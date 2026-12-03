using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaCenter.App.Controls;
using MediaCenter.App.Services;
using MediaCenter.Core;

namespace MediaCenter.App.Pages;

/// <summary>
/// Fenster „Modell und Grafikkarte“: alles über das Übersetzungsmodell (Aufbau, Größe, geladen oder nicht), den Grafikspeicher (belegt von Ollama,
/// von anderen Programmen, frei), was Ollama beim Start über die Grafikkarten festgestellt hat, und eine Diagnose, wenn das Modell nicht auf der
/// Grafikkarte läuft. Die Anzeige aktualisiert sich alle paar Sekunden, solange das Fenster offen ist.
/// </summary>
public sealed class TranslationModelPage : UserControl, IModalContent
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(4);

    /// <summary>Was ein Durchlauf von Ollama und der Grafikkarte erfahren hat.</summary>
    private sealed record Snapshot(
        string? OllamaError, string? Version, IReadOnlyList<OllamaLoadedModel> Loaded, IReadOnlyDictionary<string, OllamaModelInfo> Infos,
        IReadOnlyDictionary<string, string> InfoErrors, GpuQuery Gpu, OllamaDiscovery? Discovery);

    private readonly IShell _shell;
    private readonly StackPanel _root = new();
    private readonly DispatcherTimer _timer = new() { Interval = RefreshInterval };
    private readonly Dictionary<string, OllamaModelInfo> _infoCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly TextBlock _message = PageParts.Muted("", 13);
    private bool _refreshing;
    private bool _closed;
    private string? _blockClose;

    public string? BlockClose => _blockClose;

    public static void Show(IShell shell) =>
        shell.OpenModal("Übersetzung", "Modell und Grafikkarte", new TranslationModelPage(shell), ModalSize.Large, dismissOnScrim: true);

    private TranslationModelPage(IShell shell)
    {
        _shell = shell;
        _message.Margin = new Thickness(0, 0, 0, 12);
        _message.SetResourceReference(TextBlock.ForegroundProperty, "Accent2Brush");
        Content = _root;

        _timer.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            await RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
        };
    }

    // --- Daten ---------------------------------------------------------------------------------------------

    private IReadOnlyList<string> ConfiguredModels()
    {
        var settings = _shell.Services.Settings;
        return new[] { settings.TranslationModel, settings.TranslationModelChinese }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private async Task<Snapshot> LoadAsync(IReadOnlyList<string> models)
    {
        var gpuTask = QueryGpuAsync();
        var discovery = ReadDiscovery();

        string? error = null, version = null;
        IReadOnlyList<OllamaLoadedModel> loaded = Array.Empty<OllamaLoadedModel>();
        var infoErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var ollama = _shell.Services.Ollama();
            version = await ollama.GetVersionAsync();
            loaded = await ollama.ListLoadedAsync();
            foreach (var model in models.Where(m => !_infoCache.ContainsKey(m)))
            {
                try
                {
                    _infoCache[model] = await ollama.GetModelInfoAsync(model);
                }
                catch (OllamaException ex)
                {
                    infoErrors[model] = ex.Message;
                }
            }
        }
        catch (Exception ex) when (ex is OllamaException or ArgumentException)
        {
            error = ex.Message;
        }
        return new Snapshot(error, version, loaded, new Dictionary<string, OllamaModelInfo>(_infoCache, StringComparer.OrdinalIgnoreCase), infoErrors, await gpuTask, discovery);
    }

    private static async Task<GpuQuery> QueryGpuAsync()
    {
        try
        {
            return await NvidiaSmi.QueryAsync();
        }
        catch (InvalidDataException ex)
        {
            return new GpuQuery(Array.Empty<GpuInfo>(), ex.Message);
        }
    }

    private static OllamaDiscovery? ReadDiscovery()
    {
        try
        {
            return OllamaLog.ReadLastDiscovery();
        }
        catch (IOException)
        {
            return null; // Das Log ist eine Zusatzinformation; ist es gerade gesperrt, fehlt nur diese Zeile.
        }
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || _closed) return;

        _refreshing = true;
        try
        {
            var models = ConfiguredModels();
            var snapshot = await LoadAsync(models);
            if (!_closed) Render(models, snapshot);
        }
        finally
        {
            _refreshing = false;
        }
    }

    // --- Anzeige -------------------------------------------------------------------------------------------

    private void Render(IReadOnlyList<string> models, Snapshot s)
    {
        _root.Children.Clear();
        if (_message.Parent is Panel old) old.Children.Remove(_message);
        _message.Visibility = _message.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _root.Children.Add(_message);

        if (s.OllamaError is not null)
        {
            _root.Children.Add(Notice(DiagnosisLevel.Warning, $"Ollama antwortet nicht: {s.OllamaError}"));
        }
        if (models.Count == 0)
        {
            _root.Children.Add(Notice(DiagnosisLevel.Info, "Es ist noch kein Übersetzungsmodell gewählt (Einstellungen → Übersetzung → „Modelle von Ollama laden“)."));
        }

        var restartOffered = false;
        foreach (var model in models)
        {
            s.Infos.TryGetValue(model, out var info);
            var loaded = s.Loaded.FirstOrDefault(l => SameModel(l.Name, model));
            if (s.OllamaError is not null) continue;

            foreach (var d in OllamaDiagnosis.Evaluate(loaded, info, s.Gpu.Gpus, s.Discovery))
            {
                var showRestart = d.CanRestart && !restartOffered && OllamaProcess.CanRestart(_shell.Services.Settings.OllamaUri);
                restartOffered |= showRestart;
                _root.Children.Add(Notice(d.Level, models.Count > 1 ? $"{model}: {d.Text}" : d.Text, showRestart ? RestartButton() : null));
            }
        }

        _root.Children.Add(Actions(models, s));

        _root.Children.Add(PageParts.SectionTitle("Grafikkarte", new Thickness(0, 22, 0, 10)));
        _root.Children.Add(GpuSection(s));

        foreach (var model in models)
        {
            _root.Children.Add(PageParts.SectionTitle(model, new Thickness(0, 22, 0, 10)));
            _root.Children.Add(ModelSection(model, s));
        }

        _root.Children.Add(PageParts.SectionTitle("Ollama", new Thickness(0, 22, 0, 10)));
        _root.Children.Add(OllamaSection(models, s));
    }

    private UIElement Notice(DiagnosisLevel level, string text, UIElement? action = null)
    {
        var badge = PageParts.Badge(level switch { DiagnosisLevel.Good => "In Ordnung", DiagnosisLevel.Warning => "Achtung", _ => "Hinweis" }, highlighted: level != DiagnosisLevel.Info);
        badge.HorizontalAlignment = HorizontalAlignment.Left;
        var body = PageParts.Muted(text, 14);
        body.Margin = new Thickness(0, 8, 0, 0);
        body.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");
        var stack = new StackPanel { Children = { badge, body } };
        if (action is not null)
        {
            if (action is FrameworkElement fe) fe.Margin = new Thickness(0, 12, 0, 0);
            stack.Children.Add(action);
        }
        return PageParts.Card(stack);
    }

    private Button RestartButton()
    {
        var button = PageParts.Button("Ollama neu starten", "PrimaryButton", async (_, _) => await RestartAsync(), new Thickness(0));
        AutomationProperties.SetName(button, "Ollama neu starten");
        return button;
    }

    private UIElement Actions(IReadOnlyList<string> models, Snapshot s)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };

        var refresh = PageParts.Button("Jetzt aktualisieren", "GhostButton", async (_, _) =>
        {
            _infoCache.Clear();
            await RefreshAsync();
        });
        AutomationProperties.SetName(refresh, "Jetzt aktualisieren");
        row.Children.Add(PageParts.Compact(refresh));

        if (s.OllamaError is null)
        {
            foreach (var model in models.Where(m => !s.Loaded.Any(l => SameModel(l.Name, m)) && !s.InfoErrors.ContainsKey(m)))
            {
                var load = PageParts.Button($"„{model}“ jetzt laden", "GhostButton", async (_, _) => await LoadModelAsync(model));
                AutomationProperties.SetName(load, $"Modell {model} laden");
                row.Children.Add(PageParts.Compact(load));
            }
        }

        if (File.Exists(OllamaLog.DefaultPath))
        {
            var log = PageParts.Button("Log von Ollama öffnen", "GhostButton", (_, _) => OpenLog());
            AutomationProperties.SetName(log, "Log von Ollama öffnen");
            row.Children.Add(PageParts.Compact(log));
        }
        return row;
    }

    private UIElement GpuSection(Snapshot s)
    {
        var stack = new StackPanel();
        if (s.Gpu.Problem is not null && s.Gpu.Gpus.Count == 0)
        {
            stack.Children.Add(PageParts.Muted(s.Gpu.Problem, 14));
            return PageParts.Card(stack);
        }

        var first = true;
        foreach (var gpu in s.Gpu.Gpus)
        {
            if (!first) stack.Children.Add(PageParts.Divider(new Thickness(0, 14, 0, 14)));
            first = false;

            var ours = s.Loaded.Sum(l => l.VramBytes) / (1024 * 1024);
            var ollamaMiB = (int)Math.Min(ours, gpu.UsedMiB);
            var otherMiB = Math.Max(0, gpu.UsedMiB - ollamaMiB);

            stack.Children.Add(Kv("Name", gpu.Name));
            stack.Children.Add(Kv("Treiber", gpu.Driver));
            stack.Children.Add(Kv("Grafikspeicher gesamt", Gb(gpu.TotalMiB)));
            stack.Children.Add(Kv("Belegt von Ollama", $"{Gb(ollamaMiB)}  ({Percent(ollamaMiB, gpu.TotalMiB)})"));
            stack.Children.Add(Kv("Belegt von anderen Programmen", $"{Gb(otherMiB)}  ({Percent(otherMiB, gpu.TotalMiB)})"));
            stack.Children.Add(Kv("Frei", $"{Gb(gpu.FreeMiB)}  ({Percent(gpu.FreeMiB, gpu.TotalMiB)})"));
            stack.Children.Add(Bar(gpu.TotalMiB, ollamaMiB, otherMiB));
            if (gpu.UtilizationPercent is { } load) stack.Children.Add(Kv("Auslastung", $"{load} %"));
            if (gpu.TemperatureC is { } temp) stack.Children.Add(Kv("Temperatur", $"{temp} °C"));
            if (gpu.PowerWatts is { } watts) stack.Children.Add(Kv("Leistungsaufnahme", $"{watts.ToString("0", German)} W"));
        }
        return PageParts.Card(stack);
    }

    private UIElement ModelSection(string model, Snapshot s)
    {
        var stack = new StackPanel();
        if (s.InfoErrors.TryGetValue(model, out var problem))
        {
            stack.Children.Add(PageParts.Muted(problem, 14));
            return PageParts.Card(stack);
        }

        if (s.Infos.TryGetValue(model, out var info))
        {
            stack.Children.Add(Kv("Familie", info.Family ?? "unbekannt"));
            stack.Children.Add(Kv("Parameter", info.ParameterSize ?? "unbekannt"));
            stack.Children.Add(Kv("Quantisierung", info.Quantization ?? "unbekannt"));
            stack.Children.Add(Kv("Format", info.Format ?? "unbekannt"));
            stack.Children.Add(Kv("Größe auf der Platte", Gb(info.DiskBytes / (1024.0 * 1024.0))));
            if (info.TrainedContext is { } trained) stack.Children.Add(Kv("Trainierter Kontext", $"{trained.ToString("N0", German)} Token"));
            if (info.Capabilities.Count > 0) stack.Children.Add(Kv("Fähigkeiten", string.Join(", ", info.Capabilities.Select(Capability))));
            if (info.Modified is { } modified) stack.Children.Add(Kv("Zuletzt geändert", modified.LocalDateTime.ToString("g", German)));
            stack.Children.Add(PageParts.Divider(new Thickness(0, 12, 0, 12)));
        }

        var loaded = s.Loaded.FirstOrDefault(l => SameModel(l.Name, model));
        if (loaded is null)
        {
            stack.Children.Add(Kv("Im Speicher", "nein (wird bei der ersten Übersetzung geladen)"));
            return PageParts.Card(stack);
        }

        var vram = loaded.VramBytes;
        var ram = Math.Max(0, loaded.SizeBytes - vram);
        stack.Children.Add(Kv("Im Speicher", "ja"));
        stack.Children.Add(Kv("Läuft auf", loaded.GpuPercent switch
        {
            >= 98 => "Grafikkarte",
            0 => "Prozessor (CPU)",
            var p => $"Grafikkarte zu {p} %, Rest Prozessor",
        }));
        stack.Children.Add(Kv("Größe im Speicher", Gb(loaded.SizeBytes / (1024.0 * 1024.0))));
        stack.Children.Add(Kv("Davon im Grafikspeicher", $"{Gb(vram / (1024.0 * 1024.0))}  ({loaded.GpuPercent} %)"));
        stack.Children.Add(Kv("Davon im Arbeitsspeicher", Gb(ram / (1024.0 * 1024.0))));
        stack.Children.Add(Bar((int)(loaded.SizeBytes / (1024 * 1024)), (int)(vram / (1024 * 1024)), 0, ramLabel: true));
        if (loaded.ContextLength is { } context) stack.Children.Add(Kv("Kontext", $"{context.ToString("N0", German)} Token"));
        if (loaded.ExpiresAt is { } expires)
        {
            var left = expires - DateTimeOffset.Now;
            stack.Children.Add(Kv("Wird entladen", left.TotalSeconds > 0
                ? $"um {expires.LocalDateTime.ToString("t", German)} Uhr (in {Math.Max(1, (int)Math.Round(left.TotalMinutes))} min, wenn nichts mehr übersetzt wird)"
                : "gleich"));
        }
        return PageParts.Card(stack);
    }

    private UIElement OllamaSection(IReadOnlyList<string> models, Snapshot s)
    {
        var stack = new StackPanel();
        stack.Children.Add(Kv("Adresse", _shell.Services.Settings.OllamaUrl));
        stack.Children.Add(Kv("Version", s.Version ?? "nicht erreichbar"));

        if (s.Discovery is { } discovery)
        {
            stack.Children.Add(PageParts.Divider(new Thickness(0, 12, 0, 12)));
            stack.Children.Add(Kv("Grafikkarten-Suche", discovery.StartedAt is { } at ? $"beim Start von Ollama am {at.LocalDateTime.ToString("g", German)} Uhr" : "beim Start von Ollama"));
            foreach (var device in discovery.Devices)
            {
                var memory = device.TotalMemory is null ? "" : $", {device.TotalMemory}";
                stack.Children.Add(Kv(device.Integrated ? "Übersprungen" : "Gefunden", $"{device.Description} ({device.Library}{memory}){(device.Integrated ? " – integrierte Grafik, von Ollama nicht genutzt" : "")}"));
            }
            if (!discovery.FoundGpu) stack.Children.Add(Kv("Ergebnis", "keine Grafikkarte, Ollama rechnet nur auf dem Prozessor"));
        }

        var others = s.Loaded.Where(l => !models.Any(m => SameModel(l.Name, m))).ToList();
        if (others.Count > 0)
        {
            stack.Children.Add(PageParts.Divider(new Thickness(0, 12, 0, 12)));
            foreach (var other in others)
            {
                stack.Children.Add(Kv("Weiteres geladenes Modell", $"{other.Name}: {Gb(other.SizeBytes / (1024.0 * 1024.0))}, davon {Gb(other.VramBytes / (1024.0 * 1024.0))} im Grafikspeicher"));
            }
        }
        return PageParts.Card(stack);
    }

    // --- Aktionen ------------------------------------------------------------------------------------------

    private async Task LoadModelAsync(string model)
    {
        _blockClose = "Das Modell wird gerade geladen.";
        Say($"„{model}“ wird geladen … (bei großen Modellen dauert das bis zu einer Minute)");
        try
        {
            await _shell.Services.Ollama().LoadModelAsync(model);
            Say($"„{model}“ ist geladen.");
        }
        catch (Exception ex) when (ex is OllamaException or ArgumentException)
        {
            Say($"Laden nicht möglich: {ex.Message}");
        }
        finally
        {
            _blockClose = null;
        }
        await RefreshAsync();
    }

    private async Task RestartAsync()
    {
        const string Question =
            "Ollama und alle geladenen Modelle werden beendet und neu gestartet. Eine laufende Übersetzung bricht dabei ab (ein neuer Start setzt dort fort). " +
            "Das dauert etwa eine halbe Minute, weil Ollama die Grafikkarten dabei neu sucht.";
        if (!_shell.Confirm("Ollama neu starten?", Question, "Neu starten")) return;

        _blockClose = "Ollama wird gerade neu gestartet.";
        Say("Ollama wird neu gestartet … (etwa eine halbe Minute)");
        try
        {
            var found = await OllamaProcess.RestartAsync(_shell.Services.Ollama());
            _infoCache.Clear();
            Say(found switch
            {
                null => "Ollama läuft wieder. Was die Grafikkarten-Suche ergeben hat, steht noch nicht im Log.",
                { FoundGpu: true } => $"Ollama läuft wieder und hat die Grafikkarte gefunden: {string.Join(", ", found.Devices.Where(d => !d.Integrated).Select(d => d.Description))}.",
                _ => "Ollama läuft wieder, hat aber weiterhin keine Grafikkarte gefunden (Details unten und im Log).",
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Say($"Neustart nicht möglich: {ex.Message}");
        }
        finally
        {
            _blockClose = null;
        }
        await RefreshAsync();
    }

    /// <summary>Zeigt eine Meldung über den Karten, sofort (auch bevor die nächste Aktualisierung die Seite neu aufbaut).</summary>
    private void Say(string text)
    {
        _message.Text = text;
        _message.Visibility = Visibility.Visible;
    }

    private void OpenLog()
    {
        try
        {
            Process.Start(new ProcessStartInfo(OllamaLog.DefaultPath) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Say($"Das Log lässt sich nicht öffnen: {ex.Message}");
        }
    }

    // --- Bausteine -----------------------------------------------------------------------------------------

    private static bool SameModel(string a, string b) =>
        string.Equals(a.Contains(':') ? a : a + ":latest", b.Contains(':') ? b : b + ":latest", StringComparison.OrdinalIgnoreCase);

    private static string Gb(int mib) => Gb(mib / 1.0);

    /// <summary>Aus MiB; 1 GB sind hier 1024 MiB, wie nvidia-smi und Ollama rechnen.</summary>
    private static string Gb(double mib) => (mib / 1024.0).ToString("0.0", German) + " GB";

    private static string Percent(int part, int whole) => whole <= 0 ? "–" : $"{Math.Round(100.0 * part / whole)} %";

    private static string Capability(string name) => name switch
    {
        "completion" => "Text",
        "vision" => "Bilder",
        "thinking" => "Denken",
        "tools" => "Werkzeuge",
        "embedding" => "Embeddings",
        "insert" => "Einfügen",
        _ => name,
    };

    private static UIElement Kv(string key, string value)
    {
        var name = PageParts.Muted(key, 13);
        name.VerticalAlignment = VerticalAlignment.Top;
        var text = new TextBlock { Text = value, FontSize = 14, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "InkBrush");

        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        grid.Children.Add(name);
        grid.Children.Add(text);
        AutomationProperties.SetName(grid, $"{key}: {value}");
        return grid;
    }

    /// <summary>Balken über die Gesamtmenge: Ollama (Akzentfarbe), andere Programme, Rest frei; mit <paramref name="ramLabel"/> ist der Rest der Arbeitsspeicher.</summary>
    private static UIElement Bar(int total, int ollama, int other, bool ramLabel = false)
    {
        total = Math.Max(total, 1);
        var free = Math.Max(0, total - ollama - other);

        var grid = new Grid { Height = 12, Margin = new Thickness(0, 8, 0, 6) };
        void Segment(int part, string brush)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(part, 0), GridUnitType.Star) });
            var piece = new Border();
            piece.SetResourceReference(Border.BackgroundProperty, brush);
            Grid.SetColumn(piece, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(piece);
        }
        Segment(ollama, "AccentBrush");
        if (other > 0) Segment(other, "Accent2Brush");
        Segment(free, "LineBrush");

        var track = new Border { CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = grid, Margin = new Thickness(0, 8, 0, 6) };
        grid.Margin = new Thickness(0);
        track.Height = 12;

        var legend = PageParts.Muted(ramLabel ? "Akzentfarbe: Grafikspeicher · grau: Arbeitsspeicher" : "Akzentfarbe: Ollama · zweite Farbe: andere Programme · grau: frei", 12);
        return new StackPanel { Children = { track, legend }, Margin = new Thickness(0, 4, 0, 6) };
    }
}
