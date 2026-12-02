using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaCenter.Core;

/// <summary>Ollama (lokaler Modellserver) nicht erreichbar, Modell fehlt oder Antwort unbrauchbar. Die Meldung ist für den Nutzer gedacht.</summary>
public sealed class OllamaException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Ein Chatmodell, das auf eine Anweisung mit JSON antwortet.</summary>
public interface IChatModel
{
    /// <summary>Name des Modells; fließt in den Schlüssel des Zwischenstands ein (anderes Modell = neue Übersetzung).</summary>
    string Name { get; }

    /// <param name="jsonSchema">JSON-Schema, dem die Antwort entsprechen muss.</param>
    Task<string> ChatJsonAsync(string system, string user, string jsonSchema, CancellationToken ct);
}

public enum PlacementKind
{
    /// <summary>Das Modell ist gerade nicht geladen (vor der ersten Anfrage).</summary>
    NotLoaded,
    Gpu,
    Cpu,
    Mixed,
}

/// <param name="GpuPercent">Anteil des Modells im Grafikspeicher.</param>
public sealed record ModelPlacement(PlacementKind Kind, int GpuPercent)
{
    public string Describe() => Kind switch
    {
        PlacementKind.Gpu => "Grafikkarte",
        PlacementKind.Cpu => "Prozessor (CPU)",
        PlacementKind.Mixed => $"Grafikkarte zu {GpuPercent} %, Rest Prozessor",
        _ => "nicht geladen",
    };
}

/// <summary>Spricht mit einem lokalen Ollama (<c>http://localhost:11434</c>).</summary>
public sealed class OllamaClient(HttpClient http, Uri baseUrl)
{
    /// <summary>Die erste Anfrage lädt das Modell in den Speicher; bei großen Modellen dauert das mehrere Minuten.</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Kleiner Kontext genügt (ein Block hat rund 2000 Token) und spart Grafikspeicher für größere Modelle.</summary>
    private const int ContextTokens = 4096;

    public static readonly JsonSerializerOptions JsonOptions = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Mit abschließendem „/“, damit relative Pfade an die Adresse angehängt werden.</summary>
    public Uri BaseUrl { get; } = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");

    /// <summary>Namen der installierten Modelle („qwen3:14b“).</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default)
    {
        using var doc = await GetAsync("api/tags", ct);
        return doc.RootElement.TryGetProperty("models", out var models)
            ? models.EnumerateArray().Select(m => m.GetProperty("name").GetString()!).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : Array.Empty<string>();
    }

    /// <summary>Ob das (geladene) Modell im Grafikspeicher oder auf dem Prozessor läuft – auf der CPU dauert ein Film über eine Stunde.</summary>
    public async Task<ModelPlacement> GetPlacementAsync(string model, CancellationToken ct = default)
    {
        var loaded = await GetLoadedAsync(model, ct);
        if (loaded is null || loaded.SizeBytes <= 0) return new ModelPlacement(PlacementKind.NotLoaded, 0);

        var percent = loaded.GpuPercent;
        return percent switch
        {
            0 => new ModelPlacement(PlacementKind.Cpu, 0),
            >= 98 => new ModelPlacement(PlacementKind.Gpu, 100),
            _ => new ModelPlacement(PlacementKind.Mixed, percent),
        };
    }

    /// <summary>Alle gerade geladenen Modelle (<c>/api/ps</c>); leer, wenn keins geladen ist.</summary>
    public async Task<IReadOnlyList<OllamaLoadedModel>> ListLoadedAsync(CancellationToken ct = default)
    {
        using var doc = await GetAsync("api/ps", ct);
        if (!doc.RootElement.TryGetProperty("models", out var models)) return Array.Empty<OllamaLoadedModel>();

        return models.EnumerateArray().Select(m => new OllamaLoadedModel(
            m.GetProperty("name").GetString() ?? "",
            m.GetProperty("size").GetInt64(),
            m.TryGetProperty("size_vram", out var v) ? v.GetInt64() : 0,
            m.TryGetProperty("context_length", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null,
            m.TryGetProperty("expires_at", out var e) && e.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(e.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : null)).ToList();
    }

    /// <summary>Das geladene Modell mit diesem Namen; null, wenn es nicht geladen ist.</summary>
    public async Task<OllamaLoadedModel?> GetLoadedAsync(string model, CancellationToken ct = default) =>
        (await ListLoadedAsync(ct)).FirstOrDefault(m => SameModel(m.Name, model));

    public async Task<string> GetVersionAsync(CancellationToken ct = default)
    {
        using var doc = await GetAsync("api/version", ct);
        return doc.RootElement.TryGetProperty("version", out var v) && v.GetString() is { } text
            ? text
            : throw new OllamaException("Ollama nannte keine Version.");
    }

    /// <summary>Angaben zum installierten Modell: Größe, Aufbau, Quantisierung, trainierter Kontext, Fähigkeiten.</summary>
    /// <exception cref="OllamaException">Das Modell ist nicht installiert oder Ollama nicht erreichbar.</exception>
    public async Task<OllamaModelInfo> GetModelInfoAsync(string model, CancellationToken ct = default)
    {
        long disk = 0;
        DateTimeOffset? modified = null;
        using (var tags = await GetAsync("api/tags", ct))
        {
            if (tags.RootElement.TryGetProperty("models", out var models))
            {
                foreach (var m in models.EnumerateArray().Where(m => SameModel(m.GetProperty("name").GetString(), model)))
                {
                    disk = m.TryGetProperty("size", out var size) ? size.GetInt64() : 0;
                    modified = m.TryGetProperty("modified_at", out var at) && DateTimeOffset.TryParse(at.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed) ? parsed : null;
                }
            }
        }

        var body = new StringContent(JsonSerializer.Serialize(new { model }, JsonOptions), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Post, "api/show", body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw ErrorFor(response.StatusCode, text, model);

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            string? Detail(string key) => root.TryGetProperty("details", out var d) && d.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

            int? trained = null;
            if (root.TryGetProperty("model_info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in info.EnumerateObject().Where(p => p.Name.EndsWith(".context_length", StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.Number))
                {
                    trained = p.Value.GetInt32();
                }
            }
            var capabilities = root.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
                ? caps.EnumerateArray().Select(c => c.GetString() ?? "").Where(c => c.Length > 0).ToList()
                : new List<string>();
            return new OllamaModelInfo(model, disk, Detail("family"), Detail("parameter_size"), Detail("quantization_level"), Detail("format"), trained, capabilities, modified);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new OllamaException($"Ollama lieferte eine unerwartete Antwort: {Shorten(text)}", ex);
        }
    }

    /// <summary>Lädt das Modell in den Speicher (ohne etwas zu übersetzen), mit denselben Einstellungen wie eine Übersetzung, damit es danach nicht neu geladen wird.</summary>
    public async Task LoadModelAsync(string model, CancellationToken ct = default)
    {
        var body = new StringContent(
            JsonSerializer.Serialize(new { model, stream = false, keep_alive = "30m", options = new { num_ctx = ContextTokens } }, JsonOptions), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Post, "api/generate", body, ct);
        if (!response.IsSuccessStatusCode) throw ErrorFor(response.StatusCode, await response.Content.ReadAsStringAsync(ct), model);
    }

    public IChatModel Model(string model) => new Chat(this, model);

    private async Task<string> ChatAsync(string model, string system, string user, string jsonSchema, CancellationToken ct)
    {
        using var schema = JsonDocument.Parse(jsonSchema);
        var body = new
        {
            model,
            stream = false,
            think = false, // Denkmodelle würden sonst vor jeder Antwort überlegen: dreimal so viele Token für dieselbe Übersetzung
            format = schema.RootElement,
            keep_alive = "30m",
            options = new { temperature = 0, num_ctx = ContextTokens },
            messages = new[] { new { role = "system", content = system }, new { role = "user", content = user } },
        };

        // StringContent statt JsonContent: der Body geht mit Content-Length raus (nicht chunked), das verträgt jeder Server und Proxy.
        var json = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Post, "api/chat", json, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw ErrorFor(response.StatusCode, text, model);

        try
        {
            using var doc = JsonDocument.Parse(text);
            var content = doc.RootElement.GetProperty("message").GetProperty("content").GetString()
                ?? throw new OllamaException("Ollama lieferte eine leere Antwort.");
            // Denkmodelle liefern ihre Überlegung vor der Antwort; sie gehört nicht zum Ergebnis.
            return Regex.Replace(content, @"<think>.*?</think>", "", RegexOptions.Singleline).Trim();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new OllamaException($"Ollama lieferte eine unerwartete Antwort: {Shorten(text)}", ex);
        }
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode) throw ErrorFor(response.StatusCode, text, null);

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new OllamaException($"Ollama lieferte eine unerwartete Antwort: {Shorten(text)}", ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(method, new Uri(BaseUrl, path)) { Content = content };
            return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
        }
        catch (HttpRequestException ex)
        {
            throw new OllamaException($"Ollama ist unter {BaseUrl} nicht erreichbar. Läuft Ollama? ({ex.Message})", ex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new OllamaException($"Ollama antwortete nicht innerhalb von {RequestTimeout.TotalMinutes:0} Minuten.");
        }
    }

    private static OllamaException ErrorFor(HttpStatusCode status, string body, string? model)
    {
        var message = ErrorText(body);
        if (status == HttpStatusCode.NotFound && model is not null)
        {
            return new OllamaException($"Das Modell „{model}“ ist in Ollama nicht installiert. Mit „ollama pull {model}“ herunterladen. ({message})");
        }
        return new OllamaException($"Ollama meldet Fehler {(int)status}: {message}");
    }

    private static string ErrorText(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String) return error.GetString()!;
        }
        catch (JsonException)
        {
            // kein JSON: der Text selbst ist die Meldung
        }
        return Shorten(body);
    }

    /// <summary>„qwen3“ und „qwen3:latest“ sind dasselbe Modell.</summary>
    private static bool SameModel(string? a, string? b) =>
        string.Equals(WithTag(a), WithTag(b), StringComparison.OrdinalIgnoreCase);

    private static string WithTag(string? name) => name is null ? "" : name.Contains(':') ? name : name + ":latest";

    private static string Shorten(string text)
    {
        text = text.Trim();
        return text.Length <= 300 ? text : text[..300] + "…";
    }

    private sealed class Chat(OllamaClient client, string model) : IChatModel
    {
        public string Name => model;

        public Task<string> ChatJsonAsync(string system, string user, string jsonSchema, CancellationToken ct) =>
            client.ChatAsync(model, system, user, jsonSchema, ct);
    }
}
