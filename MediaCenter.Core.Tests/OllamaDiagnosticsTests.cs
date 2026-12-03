using System.Net;
using System.Text;
using MediaCenter.Core;

namespace MediaCenter.Core.Tests;

public sealed class OllamaDiagnosticsTests
{
    // --- nvidia-smi ----------------------------------------------------------------------------------------

    [Fact]
    public void Nvidia_smi_output_is_read()
    {
        var gpus = NvidiaSmi.Parse("NVIDIA GeForce RTX 5090 Laptop GPU, 610.47, 24463, 1200, 23000, 12, 49, 28.35\n");

        var gpu = Assert.Single(gpus);
        Assert.Equal("NVIDIA GeForce RTX 5090 Laptop GPU", gpu.Name);
        Assert.Equal("610.47", gpu.Driver);
        Assert.Equal((24463, 1200, 23000), (gpu.TotalMiB, gpu.UsedMiB, gpu.FreeMiB));
        Assert.Equal((12, 49, 28.35), (gpu.UtilizationPercent, gpu.TemperatureC, gpu.PowerWatts));
    }

    [Fact]
    public void Values_the_card_does_not_report_stay_empty_but_missing_memory_is_an_error()
    {
        var gpu = Assert.Single(NvidiaSmi.Parse("RTX, 610, 8000, 100, 7900, [N/A], [N/A], [N/A]"));
        Assert.Null(gpu.UtilizationPercent);
        Assert.Null(gpu.TemperatureC);
        Assert.Null(gpu.PowerWatts);

        Assert.Throws<InvalidDataException>(() => NvidiaSmi.Parse("RTX, 610, [N/A], 100, 7900, 1, 2, 3"));
        Assert.Throws<InvalidDataException>(() => NvidiaSmi.Parse("kaputt"));
    }

    [Fact]
    public void Several_cards_give_several_lines() =>
        Assert.Equal(2, NvidiaSmi.Parse("A, 1, 100, 1, 99, 0, 30, 5\nB, 1, 200, 1, 199, 0, 30, 5\n").Count);

    // --- Log -----------------------------------------------------------------------------------------------

    private const string CpuOnlyStart = """
        time=2026-12-02T11:48:31.947+01:00 level=INFO source=routes.go:2501 msg="Listening on [::]:11434 (version 0.40.5)"
        time=2026-12-02T11:48:31.959+01:00 level=INFO source=runner.go:60 msg="discovering available GPUs..."
        time=2026-12-02T11:48:47.333+01:00 level=INFO source=runner.go:405 msg="dropping integrated GPU; to enable, set OLLAMA_IGPU_ENABLE=1" id=0 library=Vulkan compute=0.0 name=Vulkan0 description="Intel(R) Arc(TM) 140T GPU (32GB)" pci_id=""
        time=2026-12-02T11:48:47.333+01:00 level=INFO source=types.go:50 msg="inference compute" id=cpu library=cpu compute="" name=cpu description=cpu libdirs=ollama driver="" pci_id="" type="" total="63.4 GiB" available="34.5 GiB"
        """;

    private const string CudaStart = """
        time=2026-10-17T16:24:26.562+08:00 level=INFO source=runner.go:60 msg="discovering available GPUs..."
        time=2026-10-17T16:24:41.604+08:00 level=INFO source=runner.go:405 msg="dropping integrated GPU; to enable, set OLLAMA_IGPU_ENABLE=1" id=0 library=Vulkan compute=0.0 name=Vulkan0 description="Intel(R) Arc(TM) 140T GPU (32GB)" pci_id=""
        time=2026-10-17T16:24:44.550+08:00 level=INFO source=types.go:32 msg="inference compute" id=0 filter_id=0 library=CUDA compute=12.0 name=CUDA0 description="NVIDIA GeForce RTX 5090 Laptop GPU" libdirs=ollama,cuda_v13 driver=13.3 pci_id=0000:01:00.0 type=discrete total="23.9 GiB" available="22.6 GiB"
        """;

    [Fact]
    public void A_start_without_the_graphics_card_is_recognised()
    {
        var discovery = OllamaLog.ParseLastDiscovery(CpuOnlyStart)!;

        Assert.False(discovery.FoundGpu);
        Assert.False(discovery.FoundNvidia);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 11, 48, 31, 959, TimeSpan.FromHours(1)), discovery.StartedAt);
        Assert.Contains(discovery.Devices, d => d.Library == "cpu" && d.TotalMemory == "63.4 GiB");
        Assert.Contains(discovery.Devices, d => d.Integrated && d.Description == "Intel(R) Arc(TM) 140T GPU (32GB)");
    }

    [Fact]
    public void A_start_with_cuda_is_recognised()
    {
        var discovery = OllamaLog.ParseLastDiscovery(CudaStart)!;

        Assert.True(discovery.FoundGpu);
        Assert.True(discovery.FoundNvidia);
        Assert.Contains(discovery.Devices, d => d.Library == "CUDA" && d.Description == "NVIDIA GeForce RTX 5090 Laptop GPU" && d.TotalMemory == "23.9 GiB");
    }

    [Fact]
    public void Only_the_last_discovery_counts()
    {
        var discovery = OllamaLog.ParseLastDiscovery(CudaStart + "\n" + CpuOnlyStart)!;

        Assert.False(discovery.FoundNvidia);
    }

    [Fact]
    public void A_log_without_a_discovery_gives_nothing() =>
        Assert.Null(OllamaLog.ParseLastDiscovery("""time=2026-12-02T11:48:31.947+01:00 level=INFO msg="Listening on [::]:11434" """));

    [Fact]
    public void A_missing_log_file_gives_nothing() =>
        Assert.Null(OllamaLog.ReadLastDiscovery(Path.Combine(Path.GetTempPath(), "mc-no-such-" + Guid.NewGuid().ToString("N") + ".log")));

    [Fact]
    public void The_log_is_read_while_ollama_keeps_it_open()
    {
        var path = Path.Combine(Path.GetTempPath(), "mc-ollama-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllText(path, CpuOnlyStart);
            using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);

            Assert.False(OllamaLog.ReadLastDiscovery(path)!.FoundNvidia);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // --- Diagnose ------------------------------------------------------------------------------------------

    private static readonly GpuInfo Rtx = new("NVIDIA GeForce RTX 5090 Laptop GPU", "610.47", 24463, 500, 23900, 0, 45, null);
    private static readonly OllamaModelInfo Qwen = new("qwen3.8:latest", 18_000_000_000, "qwen35", "27.3B", "Q4_K_M", "gguf", 262144, new[] { "completion" }, null);
    private static readonly OllamaDiscovery NoNvidia = new(null, new[] { new DiscoveredDevice("cpu", "cpu", "63.4 GiB", false) });
    private static readonly OllamaDiscovery WithNvidia = new(null, new[] { new DiscoveredDevice("CUDA", "RTX", "23.9 GiB", false) });

    private static OllamaLoadedModel Loaded(long size, long vram) => new("qwen3.8:latest", size, vram, 4096, null);

    [Fact]
    public void A_model_fully_on_the_card_is_good()
    {
        var d = Assert.Single(OllamaDiagnosis.Evaluate(Loaded(1000, 1000), Qwen, new[] { Rtx }, WithNvidia));

        Assert.Equal(DiagnosisLevel.Good, d.Level);
        Assert.False(d.CanRestart);
    }

    [Fact]
    public void A_cpu_model_with_a_free_card_and_a_start_without_it_points_to_a_restart()
    {
        var d = Assert.Single(OllamaDiagnosis.Evaluate(Loaded(18_025_713_497, 0), Qwen, new[] { Rtx }, NoNvidia));

        Assert.Equal(DiagnosisLevel.Warning, d.Level);
        Assert.True(d.CanRestart);
        Assert.Contains("neu starten", d.Text);
        Assert.Contains("RTX 5090", d.Text);
    }

    [Fact]
    public void A_cpu_model_with_a_full_card_blames_the_memory_not_ollama()
    {
        var full = Rtx with { UsedMiB = 20000, FreeMiB = 4000 };

        var d = Assert.Single(OllamaDiagnosis.Evaluate(Loaded(18_025_713_497, 0), Qwen, new[] { full }, WithNvidia));

        Assert.Equal(DiagnosisLevel.Warning, d.Level);
        Assert.False(d.CanRestart);
        Assert.Contains("frei", d.Text);
    }

    [Fact]
    public void A_cpu_model_without_any_card_says_so()
    {
        var d = Assert.Single(OllamaDiagnosis.Evaluate(Loaded(1000, 0), Qwen, Array.Empty<GpuInfo>(), null));

        Assert.Equal(DiagnosisLevel.Warning, d.Level);
        Assert.False(d.CanRestart);
        Assert.Contains("keine NVIDIA-Karte", d.Text);
    }

    [Fact]
    public void A_split_model_reports_its_share()
    {
        var d = Assert.Single(OllamaDiagnosis.Evaluate(Loaded(1000, 600), Qwen, new[] { Rtx }, WithNvidia));

        Assert.Equal(DiagnosisLevel.Warning, d.Level);
        Assert.Contains("60 %", d.Text);
    }

    [Fact]
    public void A_model_that_is_not_loaded_is_only_information_unless_ollama_missed_the_card()
    {
        var plain = Assert.Single(OllamaDiagnosis.Evaluate(null, Qwen, new[] { Rtx }, WithNvidia));
        Assert.Equal(DiagnosisLevel.Info, plain.Level);

        var missed = OllamaDiagnosis.Evaluate(null, Qwen, new[] { Rtx }, NoNvidia);
        Assert.Equal(2, missed.Count);
        Assert.Contains(missed, d => d.Level == DiagnosisLevel.Warning && d.CanRestart);
    }

    [Fact]
    public void A_search_that_is_still_running_is_not_a_missed_card()
    {
        var justStarted = new OllamaDiscovery(null, Array.Empty<DiscoveredDevice>());
        var integratedOnly = new OllamaDiscovery(null, new[] { new DiscoveredDevice("Vulkan", "Intel(R) Arc(TM) 140T GPU", null, true) });

        foreach (var running in new[] { justStarted, integratedOnly })
        {
            Assert.False(running.IsComplete);
            Assert.False(Assert.Single(OllamaDiagnosis.Evaluate(null, Qwen, new[] { Rtx }, running)).CanRestart);
        }
        Assert.True(NoNvidia.IsComplete);
    }

    // --- Ollama-Abfragen -----------------------------------------------------------------------------------

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static OllamaClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new HttpClient(new Handler(respond)), new Uri("http://localhost:11434"));

    [Fact]
    public async Task The_loaded_model_reports_size_vram_context_and_expiry()
    {
        var client = Client(_ => Json("""{"models":[{"name":"qwen3.8:latest","size":18025713497,"size_vram":0,"context_length":4096,"expires_at":"2026-12-02T21:44:23.2261503+01:00"}]}"""));

        var loaded = await client.GetLoadedAsync("qwen3.8");

        Assert.NotNull(loaded);
        Assert.Equal(18025713497, loaded.SizeBytes);
        Assert.Equal(0, loaded.GpuPercent);
        Assert.Equal(4096, loaded.ContextLength);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 21, 44, 23, TimeSpan.FromHours(1)).Date, loaded.ExpiresAt!.Value.Date);
        Assert.Null(await client.GetLoadedAsync("gemma3"));
    }

    [Fact]
    public async Task Model_info_combines_tags_and_show()
    {
        var client = Client(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/tags" => Json("""{"models":[{"name":"qwen3.8:latest","size":17700000000,"modified_at":"2026-12-01T10:00:00+01:00"}]}"""),
            "/api/show" => Json("""{"details":{"format":"gguf","family":"qwen35","parameter_size":"27.3B","quantization_level":"Q4_K_M"},"model_info":{"general.architecture":"qwen35","qwen35.context_length":262144},"capabilities":["completion","vision","thinking"]}"""),
            _ => Json("{}", HttpStatusCode.NotFound),
        });

        var info = await client.GetModelInfoAsync("qwen3.8");

        Assert.Equal(17_700_000_000, info.DiskBytes);
        Assert.Equal(("qwen35", "27.3B", "Q4_K_M", "gguf"), (info.Family, info.ParameterSize, info.Quantization, info.Format));
        Assert.Equal(262144, info.TrainedContext);
        Assert.Equal(new[] { "completion", "vision", "thinking" }, info.Capabilities);
        Assert.NotNull(info.Modified);
    }

    [Fact]
    public async Task Model_info_for_a_model_that_is_not_installed_is_a_clear_error()
    {
        var client = Client(request => request.RequestUri!.AbsolutePath == "/api/tags" ? Json("""{"models":[]}""") : Json("""{"error":"model 'x' not found"}""", HttpStatusCode.NotFound));

        var ex = await Assert.ThrowsAsync<OllamaException>(() => client.GetModelInfoAsync("x"));

        Assert.Contains("nicht installiert", ex.Message);
    }

    [Fact]
    public async Task The_version_is_read() =>
        Assert.Equal("0.40.5", await Client(_ => Json("""{"version":"0.40.5"}""")).GetVersionAsync());

    [Fact]
    public async Task Loading_a_model_asks_for_the_same_context_as_a_translation()
    {
        string? body = null;
        var client = Client(request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return Json("""{"done":true}""");
        });

        await client.LoadModelAsync("qwen3.8");

        Assert.Contains("\"num_ctx\":4096", body);
        Assert.Contains("\"keep_alive\":\"30m\"", body);
        Assert.DoesNotContain("\"prompt\"", body);
    }
}
