using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Kyc.API.DTOs.Processing;
using Kyc.API.Services.Processing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kyc.Tests.Integration;

/// <summary>Starts the real Python mock service (ai-engine/.venv) on a free port for contract tests.</summary>
public sealed class PythonServiceFixture : IAsyncLifetime
{
    private Process? _process;
    public HttpProcessingClient? Client { get; private set; }
    public Uri? BaseAddress { get; private set; }
    public string? SkipReason { get; private set; }

    public async Task InitializeAsync()
    {
        var root = FindRepoRoot();
        var python = root is null ? null : Path.Combine(root, "ai-engine", ".venv", "Scripts", "python.exe");
        if (python is null || !File.Exists(python))
        {
            SkipReason = "ai-engine/.venv not found; run launcher/Setup-KYC.bat first.";
            return;
        }

        var port = FreePort();
        var psi = new ProcessStartInfo(python, $"-m uvicorn main:app --host 127.0.0.1 --port {port}")
        {
            WorkingDirectory = Path.Combine(root!, "ai-engine"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["EKYC_AI_SIMULATED_LATENCY_MS"] = "0";
        // Contract tests use the mock OCR engine (synthetic text, instant start); the real engine is covered by the
        // Python test suite (ai-engine/tests/test_ocr_engine.py) and the system e2e tests.
        psi.Environment["EKYC_OCR_ENGINE"] = "mock";
        psi.Environment["EKYC_SYNTHETIC_TEST_MODE"] = "true"; // mock providers exist only in this mode (D7)
        // Decision D11: the service serves nothing but health without a key.
        var key = Guid.NewGuid().ToString("N");
        psi.Environment["EKYC_SERVICE_KEY"] = key;
        _process = Process.Start(psi)!;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        BaseAddress = new Uri($"http://127.0.0.1:{port}/");
        var http = new HttpClient(new ProcessingServiceHandler(key, null) { InnerHandler = new HttpClientHandler() })
        {
            BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(20),
        };
        Client = new HttpProcessingClient(http, NullLogger<HttpProcessingClient>.Instance);
        for (var i = 0; i < 60; i++)
        {
            if (await Client.GetHealthAsync() is not null) return;
            await Task.Delay(500);
        }
        SkipReason = "Python service did not become healthy.";
    }

    public Task DisposeAsync()
    {
        try { _process?.Kill(entireProcessTree: true); } catch { }
        return Task.CompletedTask;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "ai-engine"))) dir = dir.Parent;
        return dir?.FullName;
    }
}

public class PythonServiceContractTests(PythonServiceFixture fx) : IClassFixture<PythonServiceFixture>
{
    private static ImagePayload Image()
    {
        // A tiny valid 96x96 grey PNG generated in memory (no external files, no real data).
        using var ms = new MemoryStream();
        WritePng(ms, 96, 96, 140);
        return new ImagePayload(Convert.ToBase64String(ms.ToArray()), "image/png");
    }

    private HttpProcessingClient Client
    {
        get
        {
            Assert.True(fx.SkipReason is null, fx.SkipReason);
            return fx.Client!;
        }
    }

    [Fact]
    public async Task Health_reports_mock_mode()
    {
        var health = await Client.GetHealthAsync();
        Assert.Equal("MOCK", health!.Mode);
    }

    [Fact]
    public async Task Ocr_contract_deserialises_into_typed_dto()
    {
        var r = await Client.ExtractTextAsync(new DocumentImageRequest("t1", Image(), "SUCCESS", "PAN", "FRONT"));
        Assert.Equal("SIMULATED", r.Status);
        Assert.False(r.Succeeded);
        Assert.True(r.IsMock);
        Assert.Equal("PAN", r.DocumentType);
        Assert.True(r.ExtractedData.ContainsKey("documentNumber"));
        Assert.All(r.Confidence.Values, c => Assert.InRange(c, 0, 1));
    }

    [Fact]
    public async Task Face_and_liveness_contracts()
    {
        var match = await Client.MatchFacesAsync(new FaceMatchRequest("t2", Image(), Image(), "SUCCESS"));
        Assert.True(match.IsMock);
        Assert.InRange(match.Similarity, 0, 1);
        var live = await Client.CheckLivenessAsync(new SingleImageRequest("t3", Image(), "SPOOF"));
        Assert.False(live.IsLive);
        var face = await Client.DetectFaceAsync(new SingleImageRequest("t4", Image(), "FAILURE"));
        Assert.Equal(0, face.FaceCount);
    }

    [Fact]
    public async Task Fraud_mrz_qr_and_classification_contracts()
    {
        var img = Image();
        Assert.Equal("HIGH", (await Client.DetectFraudAsync(new DocumentImageRequest("t5", img, "SPOOF"))).RiskLevel);
        Assert.True((await Client.ReadMrzAsync(new DocumentImageRequest("t6", img, "SUCCESS", "PASSPORT"))).MrzDetected);
        Assert.True((await Client.ReadQrBarcodeAsync(new DocumentImageRequest("t7", img, "SUCCESS", "AADHAAR", "BACK"))).CodeDetected);
        Assert.NotEqual("UNKNOWN", (await Client.ClassifyDocumentAsync(new DocumentImageRequest("t8", img, "SUCCESS"))).DocumentType);
        Assert.True((await Client.DetectDocumentAsync(new DocumentImageRequest("t9", img, "SUCCESS"))).DocumentDetected);
    }

    [Fact]
    public async Task Document_analyze_contract_deserialises_and_masks_aadhaar()
    {
        var img = Image();
        var pan = await Client.AnalyzeDocumentAsync(new DocumentAnalyzeRequest("t11", "PAN",
            [new AnalyzeImage("FRONT", img)], "SUCCESS"));
        Assert.Equal("ocr-result/1.2", pan.SchemaVersion);
        Assert.False(string.IsNullOrEmpty(pan.CatalogueVersion));
        Assert.Equal("PAN", pan.DocumentType);
        Assert.Equal("MANUAL_REVIEW", pan.RecommendedAction);
        Assert.Contains("PAN_STRUCTURE_NOT_ESTABLISHED", pan.ReviewReasons);
        Assert.Equal("panNumber", pan.PrimaryIdentifierField);
        Assert.All(pan.Fields, f => Assert.InRange(f.OcrConfidence, 0, 1));
        Assert.Contains(pan.Fields, f => f.Name == "name" && f.Band == "HIGH");

        var aadhaar = await Client.AnalyzeDocumentAsync(new DocumentAnalyzeRequest("t12", "AADHAAR",
            [new AnalyzeImage("FRONT", img), new AnalyzeImage("BACK", img)], "SUCCESS"));
        var number = aadhaar.Fields.Single(f => f.Name == aadhaar.PrimaryIdentifierField).Value!;
        Assert.StartsWith("XXXXXXXX", number); // never leaves Python unmasked
        Assert.Equal(4, number.Count(char.IsDigit));

        var catalogue = await Client.GetDocumentCatalogueAsync();
        Assert.Equal(5, catalogue!.Documents.Count);
        var ocr = (await Client.GetHealthAsync())!.Ocr!;
        Assert.True(ocr.IsMock); // the fixture runs the mock engine
        Assert.Equal("READY", ocr.State);
    }

    [Fact]
    public async Task Rejected_image_maps_to_processing_rejected_with_reason()
    {
        using var black = new MemoryStream();
        WritePng(black, 96, 96, 0, other: 0);
        var ex = await Assert.ThrowsAsync<Kyc.API.Interfaces.ProcessingRejectedException>(() =>
            Client.AnalyzeDocumentAsync(new DocumentAnalyzeRequest("t13", null,
                [new AnalyzeImage("FRONT", new ImagePayload(Convert.ToBase64String(black.ToArray()), "image/png"))], "AUTO")));
        Assert.Equal("IMAGE_TOO_DARK", ex.Reason);
    }

    [Fact]
    public async Task Invalid_image_maps_to_processing_unavailable()
    {
        var bogus = new ImagePayload(Convert.ToBase64String("not an image at all, definitely"u8.ToArray()), "image/jpeg");
        await Assert.ThrowsAsync<Kyc.API.Interfaces.ProcessingUnavailableException>(() =>
            Client.DetectFaceAsync(new SingleImageRequest("t10", bogus, "AUTO")));
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    // Minimal PNG writer (uncompressed deflate blocks) to avoid an imaging dependency in tests.
    private static void WritePng(Stream s, int w, int h, byte grey, byte other = 30)
    {
        static void Chunk(Stream s, string type, byte[] data)
        {
            var len = BitConverter.GetBytes(data.Length); Array.Reverse(len); s.Write(len);
            var t = System.Text.Encoding.ASCII.GetBytes(type); s.Write(t); s.Write(data);
            var crc = BitConverter.GetBytes(Crc32([.. t, .. data])); Array.Reverse(crc); s.Write(crc);
        }
        s.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BitConverter.GetBytes(w).Reverse().ToArray().CopyTo(ihdr, 0);
        BitConverter.GetBytes(h).Reverse().ToArray().CopyTo(ihdr, 4);
        ihdr[8] = 8; ihdr[9] = 0; // 8-bit greyscale
        Chunk(s, "IHDR", ihdr);
        var raw = new byte[h * (w + 1)];
        for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) raw[y * (w + 1) + 1 + x] = (byte)((x / 8 + y / 8) % 2 == 0 ? grey : other);
        using var z = new MemoryStream();
        using (var zs = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, true)) zs.Write(raw);
        Chunk(s, "IDAT", z.ToArray());
        Chunk(s, "IEND", []);
    }
}
