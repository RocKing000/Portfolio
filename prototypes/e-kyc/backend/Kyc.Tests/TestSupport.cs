using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.DTOs.Processing;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Kyc.Tests;

public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; private set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now = Now.Add(by);
}

public static class Snapshots
{
    public static WorkflowSnapshot Default(Func<StationSnapshot, StationSnapshot>? change = null) =>
        new(Guid.NewGuid(), 1, DefaultWorkflow.Code, DefaultWorkflow.Name,
            DefaultWorkflow.Stations.Select(s => change?.Invoke(s) ?? s).ToList());
}

/// <summary>Deterministic in-process stand-in for the Python service.</summary>
public sealed class FakeProcessingClient : IProcessingClient
{
    public string Outcome { get; set; } = "SUCCESS"; // SUCCESS | FAILURE | UNAVAILABLE | LOW_FACE
    public int Calls { get; private set; }
    /// <summary>Quality implementation version the fake reports in /health (Phase 2.6); tests change it to force NOT_COMPARABLE.</summary>
    public string HealthImplementation { get; set; } = "quality-test";

    /// <summary>WS1: response types that answer with this status from a real (non-mock) provider, e.g. UNAVAILABLE.</summary>
    public Dictionary<Type, string> NoAnswer { get; } = new();

    private T Guard<T>(T value)
    {
        Calls++;
        if (Outcome == "UNAVAILABLE") throw new ProcessingUnavailableException("Processing service unavailable (fake).");
        return value is ProcessingResponse r && NoAnswer.TryGetValue(typeof(T), out var status)
            ? (T)(object)(r with { Status = status, IsMock = false }) : value;
    }

    private bool Ok => Outcome != "FAILURE";

    /// <summary>Phase 2.6: quality the fake reports for each detect call (argument: true for a shadow request). Default is constant.</summary>
    public Func<bool, ImageQuality> QualityForCall { get; set; } = _ => new ImageQuality(640, 400, 120.5, 40.25, true, []);
    /// <summary>Applies to shadow requests only (RequestId starts with "shadowq-"): UNAVAILABLE or HANG.</summary>
    public string? ShadowFailure { get; set; }
    /// <summary>Shadow requests fail as unavailable this many times, then succeed.</summary>
    public int ShadowTransientFailures { get; set; }
    public int ShadowCalls => _shadowCalls;
    public void ResetShadow() { ShadowFailure = null; ShadowTransientFailures = 0; Interlocked.Exchange(ref _shadowCalls, 0); QualityForCall = _ => new ImageQuality(640, 400, 120.5, 40.25, true, []); }
    private int _shadowCalls;

    public async Task<DocumentDetectionResponse> DetectDocumentAsync(DocumentImageRequest r, CancellationToken ct = default)
    {
        if (r.RequestId?.StartsWith("shadowq-", StringComparison.Ordinal) == true)
        {
            var n = Interlocked.Increment(ref _shadowCalls);
            if (ShadowFailure == "HANG") await Task.Delay(Timeout.Infinite, ct);
            if (ShadowFailure == "UNAVAILABLE" || n <= ShadowTransientFailures) throw new ProcessingUnavailableException("Processing service unavailable (fake, shadow).");
        }
        return Guard(new DocumentDetectionResponse { Status = Ok ? "SUCCESS" : "FAILED", IsMock = true, DocumentDetected = Ok, Quality = Ok ? QualityForCall(r.RequestId?.StartsWith("shadowq-", StringComparison.Ordinal) == true) : null });
    }

    /// <summary>Automatic capture: the issues the fake reports (empty: ready), and the last request it received.</summary>
    public List<string> CaptureIssues { get; set; } = [];
    public string? CaptureDetectedType { get; set; }
    public CaptureCheckRequest? LastCaptureCheck { get; private set; }

    public Task<CaptureCheckResponse> CheckCaptureAsync(CaptureCheckRequest r, CancellationToken ct = default)
    {
        LastCaptureCheck = r;
        return Task.FromResult(Guard(new CaptureCheckResponse { Ready = CaptureIssues.Count == 0, Issues = [.. CaptureIssues], DetectedType = CaptureDetectedType }));
    }

    public Task<DocumentClassificationResponse> ClassifyDocumentAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new DocumentClassificationResponse { Status = "SUCCESS", IsMock = true, DocumentType = "PAN", Confidence = 0.95 }));

    public Task<OcrResponse> ExtractTextAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new OcrResponse
        {
            Status = "SUCCESS", IsMock = true, DocumentType = "PAN", Side = r.Side,
            ExtractedData = r.Side == "FRONT" ? new() { ["name"] = "SAMPLE PERSON", ["documentNumber"] = "ABCDE1234F" } : new() { ["remarks"] = "NONE" },
            Confidence = r.Side == "FRONT" ? new() { ["name"] = 0.97, ["documentNumber"] = 0.99 } : new() { ["remarks"] = 0.9 },
        }));

    public Task<MrzResponse> ReadMrzAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new MrzResponse { Status = "SUCCESS", IsMock = true }));

    public Task<QrBarcodeResponse> ReadQrBarcodeAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new QrBarcodeResponse { Status = "SUCCESS", IsMock = true }));

    /// <summary>Makes the next fraud call fail as unavailable (after OCR has already succeeded).</summary>
    public bool UnavailableOnNextFraud { get; set; }

    public Task<FraudDetectionResponse> DetectFraudAsync(DocumentImageRequest r, CancellationToken ct = default)
    {
        if (UnavailableOnNextFraud)
        {
            UnavailableOnNextFraud = false;
            throw new ProcessingUnavailableException("Processing service unavailable (fake, fraud).");
        }
        return Task.FromResult(Guard(new FraudDetectionResponse { Status = "SUCCESS", IsMock = true, RiskScore = 0.05, RiskLevel = "LOW" }));
    }

    public Task<FaceDetectionResponse> DetectFaceAsync(SingleImageRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new FaceDetectionResponse { Status = "SUCCESS", IsMock = true, FaceCount = 1, Confidence = 0.95 }));

    public Task<FaceMatchResponse> MatchFacesAsync(FaceMatchRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new FaceMatchResponse
        {
            Status = "SUCCESS", IsMock = true, Similarity = Outcome == "LOW_FACE" ? 0.4 : 0.93, IsMatch = Outcome != "LOW_FACE", ReferenceThreshold = 0.8,
        }));

    public Task<LivenessResponse> CheckLivenessAsync(SingleImageRequest r, CancellationToken ct = default) =>
        Task.FromResult(Guard(new LivenessResponse { Status = "SUCCESS", IsMock = true, LivenessScore = Outcome == "LOW_FACE" ? 0.3 : 0.95, IsLive = Outcome != "LOW_FACE", Method = "FAKE" }));

    // Phase 3 liveness observations
    /// <summary>OK | NO_FACE | MULTIPLE_FACES | CHALLENGE_NOT_DONE | POOR_LIGHT | UNAVAILABLE | HANG | REJECT</summary>
    public string LiveMode { get; set; } = "OK";
    /// <summary>When true the fake reports a registered PAD model with <see cref="PadScore"/> on every usable frame.</summary>
    public bool PadAvailable { get; set; }
    public double PadScore { get; set; } = 0.95;
    public int LivenessCalls => _livenessCalls;
    public List<int> LivenessFrameCounts { get; } = [];
    private int _livenessCalls;
    /// <summary>Automated challenge: the measurement returned for each single frame (null: the generic fake below).</summary>
    public LivenessFrameObservation? LiveFrame { get; set; }
    public void ResetLiveness() { LiveFrame = null; LiveMode = "OK"; PadAvailable = false; PadScore = 0.95; Interlocked.Exchange(ref _livenessCalls, 0); LivenessFrameCounts.Clear(); }

    /// <summary>Runs inside the next liveness measurement, so that a test can do something while it is still in flight.</summary>
    public Func<Task>? WhileMeasuring { set => _whileMeasuring = value; }
    private Func<Task>? _whileMeasuring;

    public async Task<LivenessAssessResponse> AssessLivenessAsync(LivenessAssessRequest r, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _whileMeasuring, null) is { } meanwhile) await meanwhile();
        Interlocked.Increment(ref _livenessCalls);
        lock (LivenessFrameCounts) LivenessFrameCounts.Add(r.Frames.Count);
        if (LiveMode == "UNAVAILABLE" || Outcome == "UNAVAILABLE") throw new ProcessingUnavailableException("Processing service unavailable (fake, liveness).");
        if (LiveMode == "HANG") await Task.Delay(Timeout.Infinite, ct);
        if (LiveMode == "REJECT") throw new ProcessingRejectedException("FRAME_UNDECODABLE", "bad frame");
        var issues = LiveMode switch { "POOR_LIGHT" => new List<string> { "POOR_LIGHT" }, "NO_FACE" => ["NO_FACE"], "MULTIPLE_FACES" => ["MULTIPLE_FACES"], _ => [] };
        var faceCount = LiveMode switch { "NO_FACE" => 0, "MULTIPLE_FACES" => 2, _ => 1 };
        var frames = r.Frames.Select((_, i) => LiveFrame is { } scripted
            ? scripted with { Index = i, PadScore = PadAvailable && scripted.Issues.Count == 0 ? PadScore : null }
            : new LivenessFrameObservation(i, faceCount, 0.9, 0.2, 0, 0, 0.0, 0, 120, 0, 80, [.. issues],
                PadAvailable && issues.Count == 0 ? PadScore : null)).ToList();
        return new LivenessAssessResponse
        {
            Status = "SUCCESS", IsMock = false, Provider = "yunet", SchemaVersion = "liveness-observation/1.0",
            Pad = PadAvailable ? new(true, null, "fake-pad", "0") : new(false, "PAD_MODEL_NOT_INSTALLED", null, null),
            Frames = frames,
            ChallengeSteps = (r.ExpectedChallenge ?? []).Select(s => new LivenessChallengeStep(s, LiveMode != "CHALLENGE_NOT_DONE", LiveMode != "CHALLENGE_NOT_DONE" ? 2 : 0)).ToList(),
        };
    }

    // cross-document comparison
    /// <summary>OK | UNAVAILABLE | INVALID. The outcome and per-field outcomes a test wants to see.</summary>
    public string CrossMode { get; set; } = "OK";
    public string CrossOutcome { get; set; } = "PASSED";
    public CrossCheckRequest? LastCrossCheck { get; private set; }
    public int CrossCalls { get; private set; }

    public void ResetCross() { CrossMode = "OK"; CrossOutcome = "PASSED"; LastCrossCheck = null; CrossCalls = 0; }

    public Task<CrossCheckResponse> CrossCheckDocumentsAsync(CrossCheckRequest r, CancellationToken ct = default)
    {
        CrossCalls++;
        LastCrossCheck = r;
        if (CrossMode == "UNAVAILABLE" || Outcome == "UNAVAILABLE")
            throw new ProcessingUnavailableException("Processing service unavailable (fake, cross-check).");
        var refs = r.Documents.Select(d => d.DocumentRef).ToList();
        return Task.FromResult(new CrossCheckResponse
        {
            Status = "SUCCESS", IsMock = false, Provider = "fake-cross-check", Outcome = CrossMode == "INVALID" ? "GOOD" : CrossOutcome,
            Layer = "CROSS_DOCUMENT", RouteId = "cross-document-field-consistency", RouteVersion = "1",
            Fields = [new("person.full_name", CrossOutcome, [CrossOutcome == "FAILED" ? "VALUES_CONFLICT" : "VALUES_AGREE"], refs, [], "")],
        });
    }

    // face-match observations
    /// <summary>OK | PORTRAIT_NOT_FOUND | MULTIPLE_PORTRAITS | PORTRAIT_BLURRY | SELFIE_NO_FACE | SELFIE_MULTIPLE | SELFIE_BLURRY |
    /// UNAVAILABLE | HANG | CRASH | REJECT | WRONG_HASH</summary>
    public string FmMode { get; set; } = "OK";
    /// <summary>Per document type, overriding <see cref="FmMode"/>.</summary>
    public Dictionary<string, string> FmModeByType { get; } = new();
    /// <summary>When true the fake reports a loaded embedding model and, with a selfie, a similarity. None exists in reality.</summary>
    public bool FmEmbedderAvailable { get; set; }
    public string FmModelId { get; set; } = "fake-embedder";
    public double FmSimilarity { get; set; } = 0.9;
    public Dictionary<string, double> FmSimilarityByType { get; } = new();
    /// <summary>The next N comparison calls fail as unavailable, then the service recovers.</summary>
    public int FmFailuresBeforeSuccess { get; set; }
    public List<(string DocumentType, int Pages, bool Selfie)> FaceMatchRequests { get; } = [];
    public int FaceMatchCalls { get { lock (FaceMatchRequests) return FaceMatchRequests.Count; } }
    public int FaceComparisonCalls { get { lock (FaceMatchRequests) return FaceMatchRequests.Count(r => r.Selfie); } }

    public void ResetFaceMatch()
    {
        FmMode = "OK"; FmEmbedderAvailable = false; FmModelId = "fake-embedder"; FmSimilarity = 0.9; FmFailuresBeforeSuccess = 0;
        FmModeByType.Clear(); FmSimilarityByType.Clear();
        lock (FaceMatchRequests) FaceMatchRequests.Clear();
    }

    private static string Sha(ImagePayload p) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(p.ContentBase64)));

    public async Task<FaceMatchAssessResponse> AssessFaceMatchAsync(FaceMatchAssessRequest r, CancellationToken ct = default)
    {
        lock (FaceMatchRequests) FaceMatchRequests.Add((r.DocumentType, r.DocumentPages.Count, r.Selfie is not null));
        var mode = FmModeByType.GetValueOrDefault(r.DocumentType, FmMode);
        if (r.Selfie is not null && FmFailuresBeforeSuccess > 0)
        {
            FmFailuresBeforeSuccess--;
            throw new ProcessingUnavailableException("Processing service unavailable (fake, once).");
        }
        if (mode == "UNAVAILABLE") throw new ProcessingUnavailableException("Processing service unavailable (fake, face match).");
        if (mode == "HANG") await Task.Delay(Timeout.Infinite, ct);
        if (mode == "CRASH") throw new InvalidOperationException("inference exception (fake)");
        if (mode == "REJECT") throw new ProcessingRejectedException("IMAGE_UNREADABLE", "bad image");

        var found = mode is not ("PORTRAIT_NOT_FOUND" or "MULTIPLE_PORTRAITS" or "OUTSIDE_REGION");
        List<string> issues = mode switch
        {
            "PORTRAIT_NOT_FOUND" => ["PORTRAIT_NOT_FOUND"], "MULTIPLE_PORTRAITS" => ["MULTIPLE_FACES"], "PORTRAIT_BLURRY" => ["BLURRY"],
            "OUTSIDE_REGION" => ["PORTRAIT_NOT_FOUND", "PORTRAIT_OUTSIDE_EXPECTED_REGION"], _ => [],
        };
        // The portrait is on the first page only, so a back or passport address page never counts as one.
        var pages = r.DocumentPages.Select((_, i) => new PortraitObservation(i, true, true, 0, 1250, 880, found && i == 0 ? 1 : 0, found && i == 0 ? 1 : 0,
            found && i == 0, found && i == 0 ? 0.9 : null, found && i == 0 ? 190 : null, found && i == 0 ? 0.28 : null, 100, 120, 0.0, 0,
            i == 0 ? [.. issues] : ["PORTRAIT_NOT_FOUND"], r.DocumentType, "portrait-profiles/1+test",
            found && i == 0 ? [0.1, 0.3, 0.2, 0.4] : null)).ToList();
        LivenessFrameObservation? selfie = null;
        if (r.Selfie is not null)
        {
            List<string> si = mode switch { "SELFIE_NO_FACE" => ["NO_FACE"], "SELFIE_MULTIPLE" => ["MULTIPLE_FACES"], "SELFIE_BLURRY" => ["BLURRY"], _ => [] };
            var count = mode switch { "SELFIE_NO_FACE" => 0, "SELFIE_MULTIPLE" => 2, _ => 1 };
            selfie = new LivenessFrameObservation(0, count, 0.9, 0.2, 0, 0, 0.0, 0, 120, 0, 80, si, null);
        }
        var hashes = r.DocumentPages.Select(Sha).ToList();
        if (mode == "WRONG_HASH") hashes[0] = new string('0', 64);
        return new FaceMatchAssessResponse
        {
            Status = "SUCCESS", IsMock = false, Provider = "yunet", SchemaVersion = "face-match-observation/1.1",
            Embedder = FmEmbedderAvailable ? new(true, null, FmModelId, "0") : new(false, "MODEL_NOT_INSTALLED", null, null),
            Pages = pages, Selfie = selfie, DocumentSha256 = hashes, SelfieSha256 = r.Selfie is null ? null : Sha(r.Selfie),
            Similarity = FmEmbedderAvailable && r.Selfie is not null && found ? FmSimilarityByType.GetValueOrDefault(r.DocumentType, FmSimilarity) : null,
        };
    }

    public Task<ProcessingHealth?> GetHealthAsync(CancellationToken ct = default) =>
        Task.FromResult<ProcessingHealth?>(new ProcessingHealth("Healthy", "fake", "test", "MOCK",
            new OcrReadinessInfo("fake-ocr", "1.0", false, "READY", true, null, "IND-DOCS-TEST", "ocr-result/1.1", 2, 30), new QualityVersionInfo(HealthImplementation, "test-config")));

    // Phase 2 document analysis
    /// <summary>Document type the fake "reads": AADHAAR, PAN, PASSPORT, DRIVING_LICENSE, VOTER_ID or null (unsupported).</summary>
    public string? AnalyzeDocumentType { get; set; } = "PAN";
    /// <summary>PROCEED | MANUAL_REVIEW | RETRY</summary>
    public string AnalyzeAction { get; set; } = "PROCEED";
    /// <summary>When set, the fake rejects the image with this reason (HTTP 422 equivalent).</summary>
    public string? AnalyzeRejectReason { get; set; }
    public bool AnalyzeFullAadhaarVisible { get; set; }
    public string AnalyzeMrzStatus { get; set; } = "CHECK_DIGITS_VALID";
    /// <summary>R1: the driving licence "valid till" date the fake reads (yyyy-MM-dd); null = not read.</summary>
    public string? AnalyzeDlValidTill { get; set; } = "2039-03-14";
    /// <summary>R1: forces the fake's expiry decision, as "STATUS:CODE" (e.g. "UNRESOLVED:EXPIRY_DATE_AMBIGUOUS").</summary>
    public string? AnalyzeExpiryOverride { get; set; }
    /// <summary>Behaves like a pre-R1 service: no expiry decision for a driving licence.</summary>
    public bool SuppressExpiry { get; set; }

    /// <summary>"Today" as the processing service sees it: the calendar date in Asia/Kolkata.</summary>
    public static DateOnly TodayInIndia() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata")).DateTime);
    /// <summary>Stage 5: when true the fake "reads" the document type the request asks for (a document matching its requirement).</summary>
    public bool AnalyzeFollowHint { get; set; } = true; // read a document matching what each requirement asks for, unless a test says otherwise
    /// <summary>Stage 5: expected type (hint) to the type the fake actually "reads" (null = unsupported): a wrong document.</summary>
    public Dictionary<string, string?> AnalyzeActualByHint { get; } = new();
    /// <summary>Stage 5: expected type (hint) to the recommended action for that requirement.</summary>
    public Dictionary<string, string> AnalyzeActionByHint { get; } = new();
    public void ResetAnalyze() { AnalyzeFollowHint = true; AnalyzeActualByHint.Clear(); AnalyzeActionByHint.Clear(); AnalyzeCalls = 0; AnalyzeRequests.Clear(); }
    public int AnalyzeCalls { get; private set; }
    public List<DocumentAnalyzeRequest> AnalyzeRequests { get; } = [];

    /// <summary>Fictitious, format-valid identifiers (the same values as ai-engine/modules/ocr/synthetic.py).</summary>
    public static readonly IReadOnlyDictionary<string, string> FullIdentifiers = new Dictionary<string, string>
    {
        ["AADHAAR"] = "234567890124", ["PAN"] = "ABCPD1234E", ["PASSPORT"] = "T9876543",
        ["DRIVING_LICENSE"] = "MH1220190012345", ["VOTER_ID"] = "XYZ1234567",
    };

    public static readonly IReadOnlyDictionary<string, string> PrimaryFields = new Dictionary<string, string>
    {
        ["AADHAAR"] = "aadhaarNumber", ["PAN"] = "panNumber", ["PASSPORT"] = "passportNumber",
        ["DRIVING_LICENSE"] = "licenceNumber", ["VOTER_ID"] = "epicNumber",
    };

    /// <summary>Runs once while a reading is being made (to change the case underneath it).</summary>
    public Func<Task>? DuringAnalysis { get; set; }
    private async Task<DocumentAnalyzeResponse> AnalyzeAfter(Func<Task> during, DocumentAnalyzeRequest r, CancellationToken ct)
    {
        await during();
        return await AnalyzeDocumentAsync(r, ct);
    }

    public Task<DocumentAnalyzeResponse> AnalyzeDocumentAsync(DocumentAnalyzeRequest r, CancellationToken ct = default)
    {
        AnalyzeCalls++;
        AnalyzeRequests.Add(r);
        if (DuringAnalysis is { } during) { DuringAnalysis = null; return AnalyzeAfter(during, r, ct); }
        Guard(0);
        if (AnalyzeRejectReason is { } reason) throw new ProcessingRejectedException(reason, "The image could not be processed.");
        if (NoAnswer.TryGetValue(typeof(DocumentAnalyzeResponse), out var noAnswer))
            return Task.FromResult(new DocumentAnalyzeResponse { Status = noAnswer, IsMock = false, Provider = "none" });
        // Stage 5 test support: per-requirement behaviour keyed by the expected type the request carries (the hint).
        var hint = r.DocumentTypeHint;
        var act = hint is not null && AnalyzeActionByHint.TryGetValue(hint, out var perHint) ? perHint : AnalyzeAction;
        var type = Outcome == "FAILURE" ? null
            : hint is not null && AnalyzeActualByHint.TryGetValue(hint, out var actual) ? actual
            : hint is not null && AnalyzeFollowHint ? hint : AnalyzeDocumentType;
        var fields = new List<OcrFieldResult>();
        var review = new List<string>();
        var retry = new List<string>();
        var warnings = new List<string>();
        var reject = new List<string>();
        OcrExpiryInfo? expiry = null;
        if (type is not null)
        {
            var full = FullIdentifiers[type];
            // Like the real service: Aadhaar leaves Python masked; other identifiers arrive in full.
            var id = type == "AADHAAR" ? "XXXXXXXX" + full[^4..] : full;
            var band = act == "PROCEED" ? "HIGH" : act == "MANUAL_REVIEW" ? "MEDIUM" : "LOW";
            fields.Add(new(PrimaryFields[type], "Identifier", id, 0.97, 0.9, band, "VALID", null, true, "PRIMARY_IDENTIFIER", "FRONT"));
            fields.Add(new("name", "Name", "SAMPLE PERSON", 0.97, 1.0, band, "VALID", null, true, "PERSONAL", "FRONT"));
            fields.Add(new("dateOfBirth", "Date of birth", "1990-08-14", 0.97, 1.0, "HIGH", "VALID", null, true, "PERSONAL", "FRONT"));
            if (r.Images.Any(i => i.Side == "BACK"))
                fields.Add(new("address", "Address", "12 DEMO STREET, TESTCITY", 0.95, 1.0, "HIGH", "VALID", null, false, "PERSONAL", "BACK"));
            if (type == "PASSPORT")
                fields.Add(new("mrzStatus", "MRZ", AnalyzeMrzStatus, 0.98, 1.0, "HIGH", "VALID", null, false, "DOCUMENT_META", "FRONT"));
            if (type == "AADHAAR")
                fields.Add(new("aadhaarFormat", "Aadhaar format", AnalyzeFullAadhaarVisible ? "FULL_NUMBER_VISIBLE" : "MASKED",
                    0.97, 0.9, "HIGH", "VALID", null, false, "DOCUMENT_META", "FRONT"));
            if (type == "DRIVING_LICENSE")
            {
                // Like the real service (rule R1): validTill is required and decides the expiry.
                fields.Add(new("validTill", "Valid till", AnalyzeDlValidTill, AnalyzeDlValidTill is null ? 0 : 0.97, AnalyzeDlValidTill is null ? 0 : 1.0,
                    AnalyzeDlValidTill is null ? "LOW" : band, AnalyzeDlValidTill is null ? "MISSING" : "VALID", null, true, "DOCUMENT_META", "FRONT"));
                var today = TodayInIndia();
                (string Status, string Code) e = AnalyzeExpiryOverride is { } o ? (o.Split(':')[0], o.Split(':')[1])
                    : AnalyzeDlValidTill is null ? ("UNRESOLVED", "EXPIRY_NOT_READ")
                    : act == "RETRY" ? ("UNRESOLVED", "EXPIRY_LOW_CONFIDENCE")
                    : act == "MANUAL_REVIEW" ? ("UNRESOLVED", "EXPIRY_UNCERTAIN")
                    : DateOnly.Parse(AnalyzeDlValidTill) < today ? ("EXPIRED", "DOCUMENT_EXPIRED")
                    : DateOnly.Parse(AnalyzeDlValidTill) == today ? ("VALID", "EXPIRES_TODAY") : ("VALID", "EXPIRY_VALID");
                expiry = new OcrExpiryInfo("validTill", "VALID_THROUGH_EXPIRY_DATE", e.Status, e.Code, today.ToString("yyyy-MM-dd"), "Asia/Kolkata");
                if (e.Status == "EXPIRED") { reject.Add("DOCUMENT_EXPIRED"); warnings.Add("DOCUMENT_EXPIRED"); }
                else if (e.Status == "UNRESOLVED")
                {
                    if (e.Code is "EXPIRY_NOT_READ" or "EXPIRY_LOW_CONFIDENCE") retry.Add(e.Code); else review.Add(e.Code);
                    if (AnalyzeDlValidTill is null) retry.Add("VALIDTILL_NOT_READ");
                }
            }
            if (AnalyzeFullAadhaarVisible) { warnings.Add("FULL_AADHAAR_VISIBLE"); review.Add("FULL_AADHAAR_VISIBLE"); }
            if (act == "MANUAL_REVIEW") review.Add("NAME_MEDIUM_CONFIDENCE");
            if (act == "RETRY") retry.Add("NAME_LOW_CONFIDENCE");
        }
        else
        {
            retry.Add("UNSUPPORTED_DOCUMENT");
            warnings.Add("UNSUPPORTED_DOCUMENT");
        }
        var action = type is null ? "RETRY" : AnalyzeFullAadhaarVisible && act == "PROCEED" ? "MANUAL_REVIEW" : act;
        if (reject.Count > 0) action = "REJECT";
        else if (retry.Count > 0) action = "RETRY";
        else if (review.Count > 0 && action == "PROCEED") action = "MANUAL_REVIEW";
        var pages = new List<OcrPageTextResult>();
        if (type is not null)
        {
            if (r.IncludeText && type is "AADHAAR" or "PAN" or "PASSPORT")
            {
                var printed = type == "AADHAAR" ? "XXXX XXXX " + FullIdentifiers[type][^4..] : FullIdentifiers[type];
                var hidden = "XXXXXX" + FullIdentifiers[type][^4..];
                pages = r.Images.Select(i => new OcrPageTextResult(i.Side, i.Side == "FRONT"
                    ? [new(0, printed, hidden, 0.97, [0.1, 0.1, 0.5, 0.2]), new(1, "SAMPLE PERSON", "SAMPLE PERSON", 0.97, [0.1, 0.3, 0.5, 0.4])]
                    : [new(0, "12 DEMO STREET, TESTCITY", "12 DEMO STREET, TESTCITY", 0.95, [0.1, 0.1, 0.8, 0.2])])).ToList();
            }
            fields = fields.Select(f => f with
            {
                CanonicalKey = Kyc.API.Services.Ocr.OcrRegistry.Documents[type].Fields.FirstOrDefault(x => x.Name == f.Name)?.CanonicalKey ?? "",
                Status = f.Value is null ? "UNAVAILABLE" : f.Band == "HIGH" ? "USABLE" : "AMBIGUOUS",
                Source = f.Value is null ? null : "OCR",
            }).ToList();
        }
        return Task.FromResult(new DocumentAnalyzeResponse
        {
            Pages = pages, RegistryVersion = Kyc.API.Services.Ocr.OcrRegistry.Version,
            Status = type is null ? "FAILED" : action switch { "PROCEED" => "SUCCESS", "MANUAL_REVIEW" => "LOW_CONFIDENCE", _ => "FAILED" }, IsMock = false, Provider = "fake-ocr", Warnings = warnings,
            SchemaVersion = "ocr-result/1.1", CatalogueVersion = "IND-DOCS-TEST", DocumentType = type,
            ClassificationConfidence = type is null ? 0.1 : 1.0, RecommendedAction = action,
            PrimaryIdentifierField = type is null ? null : PrimaryFields[type], Fields = fields, ReviewReasons = review, RetryReasons = retry,
            RejectReasons = reject, Expiry = SuppressExpiry ? null : expiry,
            Sides = r.Images.Select(i => new OcrSideReport(i.Side, new OcrImageQuality(1000, 630, 180, 60, 300, []), true, 0, ["validate"], 8)).ToList(),
            Timings = new() { ["preprocessMs"] = 50, ["ocrMs"] = 2000, ["extractionMs"] = 5, ["totalMs"] = 2060 },
            Thresholds = new() { ["high"] = 0.85, ["low"] = 0.6 },
            Engine = new OcrEngineInfo("fake-ocr", "1.0", "none"),
        });
    }

    public Task<DocumentCatalogueInfo?> GetDocumentCatalogueAsync(CancellationToken ct = default) =>
        Task.FromResult<DocumentCatalogueInfo?>(new DocumentCatalogueInfo("IND-DOCS-TEST", new() { ["high"] = 0.85, ["low"] = 0.6 },
            PrimaryFields.Select(kv => new CatalogueDocumentInfo(kv.Key, kv.Key, kv.Value,
                [new CatalogueFieldInfo(kv.Value, "Identifier", "identifier", true, "PRIMARY_IDENTIFIER", "x")])).ToList()));
}

/// <summary>Hosts the real API against a throw-away SQL Server LocalDB database.</summary>
public class KycApiFactory : WebApplicationFactory<Program>
{
    public const string AdminPassword = "Test-Admin-Pass-1";
    public const string OperatorPassword = "Test-Operator-Pass-1";

    private readonly string _dbName = $"EKyc_Test_{Guid.NewGuid():N}";
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ekyc-tests", Guid.NewGuid().ToString("N"));

    private readonly bool _tasksEnabled;
    public KycApiFactory() : this(false) { }
    /// <summary>tasksEnabled starts the real task coordinator inside the test host (default: off, tests drive it explicitly).</summary>
    protected KycApiFactory(bool tasksEnabled) => _tasksEnabled = tasksEnabled;
    /// <summary>The product behaviour (true). Tests of features that read the images of a finished session turn it off.</summary>
    protected virtual bool PurgeOnDecision => true;
    /// <summary>Extra in-memory configuration for derived factories.</summary>
    protected virtual IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>();

    /// <summary>
    /// TEST ONLY. Stands in for approved verification models, which do not exist, so that a test can reach what follows an
    /// automated approval (retention of finished cases, the purge after a pass, workflow routing). Off by default; the product
    /// has no such switch, and ApprovalGateTests exercise the real gate.
    /// </summary>
    public bool AssumeModelsApproved { get; set; }

    /// <summary>TEST ONLY. A check that starts failing after a request was made.</summary>
    public string? ExtraBlocker { get; set; }

    private sealed class StandInApprovalGate(KycApiFactory factory, AutomatedApprovalGate real) : IAutomatedApprovalGate
    {
        public async Task<IReadOnlyList<string>> BlockersAsync(Guid sessionId, CancellationToken ct)
        {
            if (factory.AssumeModelsApproved) return [];
            var blockers = await real.BlockersAsync(sessionId, ct);
            return factory.ExtraBlocker is { } extra ? [.. blockers, extra] : blockers;
        }
    }

    public FakeProcessingClient Processing { get; } = new();
    /// <summary>Scripted identification: the test decides what each synthetic image "is" (byte 3 of the image). Orchestration tests only.</summary>
    public ScriptedIdentification Identification { get; } = new();
    /// <summary>Every log message written by the test host (for leakage checks).</summary>
    public LogSink Logs { get; } = new();
    /// <summary>Evidence storage root of this test host (a temp folder).</summary>
    public string StoragePath => _storage;

    /// <summary>
    /// Replaces the AD-11 eligibility policy with one that permits everything, so that what happens around a second approval can
    /// still be tested. With the product's policy no such case can be approved. Never used by a test of the policy itself.
    /// </summary>
    protected virtual bool ExceptionsUnrestricted => false;

    /// <summary>
    /// Replaces the closed production routing fuse, so that the orchestration of a routed journey can be tested with synthetic
    /// bytes. Off by default: every other host has the product's fuse. It exists only in this test assembly.
    /// </summary>
    protected virtual bool RoutingOpened => false;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        if (RoutingOpened)
            builder.ConfigureTestServices(s => s.Replace(ServiceDescriptor.Singleton<Kyc.API.Services.Identification.IRoutingFuse, OpenRoutingForTests>()));
        if (ExceptionsUnrestricted)
            builder.ConfigureTestServices(s => s.Replace(ServiceDescriptor.Singleton<Kyc.API.Services.Assurance.IExceptionEligibility, PermitEveryException>()));
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:KycDatabase"] = $@"Server={TestSql.Server};Database={_dbName};Trusted_Connection=True;TrustServerCertificate=True",
            ["Storage:RootPath"] = _storage,
            ["Seed:AdminPassword"] = AdminPassword,
            ["Seed:OperatorPassword"] = OperatorPassword,
            ["Seed:CredentialsFile"] = Path.Combine(_storage, "creds.txt"),
            // Tests run on the workflow the product is meant to default to (owner decision D21); the legacy compatibility set pins the old one.
            ["Seed:DefaultWorkflow"] = ApiHelpers.SeededDefault,
            ["Jwt:SigningKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64)),
            // The product turns the automated liveness check on; tests of the other journeys use the plain selfie.
            ["Liveness:Enabled"] = "false",
            ["Liveness:BlinkExperimental"] = "false",
            // On in the product (with no model it sends every case to a person); its own tests turn it on.
            ["FaceMatch:Enabled"] = "false",
            ["RateLimiting:Enabled"] = "false",
            ["Storage:EncryptionKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            // Background loops off: tests run the expiry / retention jobs explicitly with a controllable clock.
            ["Tasks:Enabled"] = _tasksEnabled ? "true" : "false",
            ["Tasks:EnableDiagnosticTasks"] = "true",
            ["Tasks:PollingIntervalMilliseconds"] = "100",
            ["Tasks:HeartbeatIntervalSeconds"] = "1",
            ["Tasks:LeaseSeconds"] = "5",
            ["Tasks:RetryBaseDelaySeconds"] = "0",
            ["SessionExpiry:Enabled"] = "false",
            ["Retention:Enabled"] = "true",
            ["Retention:SweepIntervalMinutes"] = "10000",
            ["Retention:PurgeWorkerEnabled"] = "false",
            ["Retention:PurgeRawOnFinalDecision"] = PurgeOnDecision ? "true" : "false",
            ["AllowedHosts"] = "*",
            // The seeded face match is a mock that is off by default; the pre-Phase-3 tests exercise it explicitly.
            ["Biometrics:AllowMockFaceMatch"] = "true",
            // The "request information" reviewer action is off by default; the tests of that earlier behaviour use it explicitly.
            ["Review:AllowRequestInfo"] = "true",
        }));
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(ExtraSettings));
        builder.ConfigureLogging(l => l.AddProvider(Logs));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IProcessingClient>();
            services.AddSingleton<IProcessingClient>(Processing);
            services.RemoveAll<Kyc.API.Services.Identification.IIdentificationClient>();
            services.AddSingleton<Kyc.API.Services.Identification.IIdentificationClient>(Identification);
            services.AddScoped<AutomatedApprovalGate>();
            services.RemoveAll<IAutomatedApprovalGate>();
            services.AddScoped<IAutomatedApprovalGate>(sp => new StandInApprovalGate(this, sp.GetRequiredService<AutomatedApprovalGate>()));
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                using var scope = Services.CreateScope();
                scope.ServiceProvider.GetRequiredService<KycDbContext>().Database.EnsureDeleted();
            }
            catch { /* best effort cleanup */ }
            try { Directory.Delete(_storage, true); } catch { }
        }
        base.Dispose(disposing);
    }
}

public static class ApiHelpers
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private static readonly AsyncLocal<string?> Chosen = new();

    /// <summary>Which document the old capture call stands for on a requirement session (default: the Aadhaar card, front and back).</summary>
    public static void Use(string requirement) => Chosen.Value = requirement;

    /// <summary>The workflow a freshly seeded test database defaults to.</summary>
    public const string SeededDefault = "ONE_IDENTITY_DOCUMENT";

    /// <summary>
    /// Makes the old single-document workflow the default for this factory's database, for the legacy compatibility set: tests
    /// whose subject is the single-document station path (capture method, station timing, driving licence and voter documents)
    /// that stored cases and sessions started before the change still use. Everything else runs on the seeded default.
    /// </summary>
    public static async Task<IAsyncDisposable> UseLegacyWorkflowAsync(this KycApiFactory f)
    {
        await SetSeededDefaultAsync(f, DefaultWorkflow.Code);
        return new LegacyScope(f);
    }

    private static async Task SetSeededDefaultAsync(KycApiFactory f, string code)
    {
        var admin = await f.LoginAsync("admin", KycApiFactory.AdminPassword);
        var all = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<WorkflowDefinitionDto>>();
        var wanted = all.Single(d => d.Code == code);
        if (!wanted.IsDefault) (await admin.PostAsync($"/api/workflows/definitions/{wanted.Id}/default", null)).EnsureSuccessStatusCode();
    }

    /// <summary>Puts the seeded default back when a single test that needed the old workflow ends.</summary>
    private sealed class LegacyScope(KycApiFactory f) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await SetSeededDefaultAsync(f, SeededDefault);
    }

    public static byte[] Jpeg(int size = 4096)
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF;
        return bytes;
    }

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<T>(Json))!;

    public static async Task<(SessionStateDto State, HttpClient Client)> NewSessionAsync(this KycApiFactory f)
    {
        var client = f.CreateClient();
        var created = await (await client.PostAsync("/api/kyc/sessions", null)).ReadAsync<CreateSessionResponse>();
        client.DefaultRequestHeaders.Add("X-KYC-Session-Token", created.AccessToken);
        return (created.Session, client);
    }

    /// <summary>
    /// The old single-document capture call. On a session that uses requirements (the one-identity-document workflow) the same
    /// call is carried out as the requirement capture of the Aadhaar card, and the answer is the session state, as before. The
    /// selfie goes through the unchanged route.
    /// </summary>
    public static async Task<HttpResponseMessage> CaptureAsync(this HttpClient c, Guid id, EvidenceType type, byte[]? content = null)
    {
        RequirementsOverviewDto? overview = type is EvidenceType.DOCUMENT_FRONT or EvidenceType.DOCUMENT_BACK
            ? await (await c.GetAsync($"/api/kyc/sessions/{id}/requirements")).ReadAsync<RequirementsOverviewDto>() : null;
        if (overview is { UsesRequirements: true })
        {
            var requirement = Chosen.Value ?? "AADHAAR_ID";
            // "Front" is the document's first page and "back" its second: an Aadhaar card's two sides, or a passport's two pages.
            var pages = overview.Requirements.Single(r => r.Key == requirement).Sides.OrderBy(s => s.Sequence).ToList();
            var side = pages.ElementAtOrDefault(type == EvidenceType.DOCUMENT_FRONT ? 0 : 1);
            if (side is null) return await c.GetAsync($"/api/kyc/sessions/{id}"); // this document has no such page
            var sideKey = side.SideKey;
            var attempt = side.AttemptsUsed;
            var part = new MultipartFormDataContent();
            part.Add(new StringContent(attempt.ToString()), "expectedAttempt");
            var image = new ByteArrayContent(content ?? Jpeg());
            image.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            part.Add(image, "file", "capture.jpg");
            var done = await c.PostAsync($"/api/kyc/sessions/{id}/requirements/{requirement}/sides/{sideKey}/capture", part);
            if (!done.IsSuccessStatusCode) return done;
            var state = await c.GetAsync($"/api/kyc/sessions/{id}");
            state.StatusCode = done.StatusCode;
            return state;
        }
        return await LegacyCaptureAsync(c, id, type, content);
    }

    /// <summary>The single-document capture route itself, without the requirement adapter (for tests of that route).</summary>
    public static Task<HttpResponseMessage> LegacyCaptureAsync(this HttpClient c, Guid id, EvidenceType type, byte[]? content = null)
    {
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(type.ToString()), "captureType");
        var file = new ByteArrayContent(content ?? Jpeg());
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "capture.jpg");
        return c.PostAsync($"/api/kyc/sessions/{id}/capture", form);
    }

    /// <summary>Drives a new session to MANUAL_REVIEW (face match below threshold until retries are exhausted).</summary>
    public static async Task<(SessionStateDto State, HttpClient Client)> ManualReviewSessionAsync(this KycApiFactory f)
    {
        f.Processing.Outcome = "SUCCESS";
        var (state, client) = await f.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        f.Processing.Outcome = "LOW_FACE";
        SessionStateDto s = state;
        for (var i = 0; i < 3; i++) s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        f.Processing.Outcome = "SUCCESS";
        if (s.Status != SessionStatus.MANUAL_REVIEW) throw new InvalidOperationException($"Expected MANUAL_REVIEW, got {s.Status}");
        return (s, client);
    }

    /// <summary>Drives a new session through checks that all pass but are simulated: it ends with a person, never as a pass.</summary>
    public static async Task<(SessionStateDto State, HttpClient Client, byte[] DocumentFront)> ManualReviewAfterSimulatedPassAsync(this KycApiFactory f)
    {
        f.Processing.Outcome = "SUCCESS";
        var (state, client) = await f.NewSessionAsync();
        var front = Jpeg(6000);
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT, front)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        var done = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        return (done, client, front);
    }

    /// <summary>Drives a new session to COMPLETED / DEMO_PASSED. Needs the test-only stand-in: the product cannot get there.</summary>
    public static async Task<(SessionStateDto State, HttpClient Client, byte[] DocumentFront)> CompletedSessionAsync(this KycApiFactory f)
    {
        f.Processing.Outcome = "SUCCESS";
        var assumed = f.AssumeModelsApproved;
        f.AssumeModelsApproved = true;
        var (state, client) = await f.NewSessionAsync();
        var front = Jpeg(6000);
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT, front)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        var done = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        f.AssumeModelsApproved = assumed;
        if (done.Status != SessionStatus.COMPLETED) throw new InvalidOperationException($"Expected COMPLETED, got {done.Status}");
        return (done, client, front);
    }

    public static async Task<HttpClient> LoginAsync(this KycApiFactory f, string user, string password)
    {
        var client = f.CreateClient();
        var r = await client.PostAsJsonAsync("/api/auth/login", new LoginRequest(user, password));
        r.EnsureSuccessStatusCode();
        var login = await r.ReadAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);
        return client;
    }
}

/// <summary>Staff decisions as the policy requires them (decision D4): every approval today departs from checks that did not pass.</summary>
public static class ReviewSupport
{
    public const string Rationale = "Compared the selfie with the document images of this case by eye";
    public const string ExceptionRationale = "No approved method can verify this case, so both images were examined side by side and they agree";

    /// <summary>
    /// A separate person holding only second-approval authority. The seeded administrator also gets a staff reference, as
    /// provisioning would give it: without one nobody can be shown to be independent of it.
    /// </summary>
    public static Task<HttpClient> ApproverAsync(this KycApiFactory f, string userName = "approver") =>
        f.StaffAsync(userName, "TEST-" + userName, Roles.IndependentApprover);

    /// <summary>An account with exactly these roles and this staff reference (null: not recorded), signed in.</summary>
    public static async Task<HttpClient> StaffAsync(this KycApiFactory f, string userName, string? personReference, params string[] roles)
    {
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
            var admin = await db.Users.SingleAsync(u => u.UserName == "admin");
            admin.PersonReference ??= "TEST-ADMIN";
            var normalized = userName.ToUpperInvariant();
            if (!await db.Users.AnyAsync(u => u.NormalizedUserName == normalized))
            {
                var user = new Kyc.API.Entities.User
                {
                    Id = Guid.NewGuid(), UserName = userName, NormalizedUserName = normalized, DisplayName = userName, PasswordHash = "",
                    PersonReference = personReference?.ToUpperInvariant(),
                    SecurityStamp = Kyc.API.Services.Auth.AuthService.NewStamp(),
                };
                user.PasswordHash = scope.ServiceProvider
                    .GetRequiredService<Microsoft.AspNetCore.Identity.IPasswordHasher<Kyc.API.Entities.User>>()
                    .HashPassword(user, KycApiFactory.AdminPassword);
                foreach (var name in roles)
                    user.UserRoles.Add(new Kyc.API.Entities.UserRole
                    {
                        User = user, Role = await db.Roles.SingleAsync(r => r.Name == name), AssignedAt = DateTimeOffset.UtcNow,
                    });
                db.Users.Add(user);
            }
            await db.SaveChangesAsync();
        }
        return await f.LoginAsync(userName, KycApiFactory.AdminPassword);
    }

    public static async Task<List<Guid>> CurrentEvidenceAsync(this KycApiFactory f, Guid sessionId)
    {
        using var scope = f.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<KycDbContext>().CapturedEvidence
            .Where(e => e.KycSessionId == sessionId && e.IsCurrent && e.DeletedAt == null).Select(e => e.Id).ToListAsync();
    }

    public static Task<HttpResponseMessage> ReviewAsync(this HttpClient staff, Guid sessionId, ReviewAction action,
        string comment = Rationale, IReadOnlyList<Guid>? evidence = null, string? category = null) =>
        staff.PostAsJsonAsync($"/api/reviews/{sessionId}/actions",
            new { action = action.ToString(), comment, evidenceRefs = evidence, reasonCategory = category });

    public static Task<HttpResponseMessage> RejectAsync(this HttpClient staff, Guid sessionId, string comment = Rationale) =>
        staff.ReviewAsync(sessionId, ReviewAction.REJECT, comment, category: "DOCUMENT_MISMATCH");

    public static async Task<HttpResponseMessage> RequestExceptionAsync(this KycApiFactory f, HttpClient reviewer, Guid sessionId,
        string comment = ExceptionRationale, IReadOnlyList<Guid>? evidence = null, IReadOnlyList<string>? excepted = null) =>
        await reviewer.PostAsJsonAsync($"/api/reviews/{sessionId}/actions", new
        {
            action = nameof(ReviewAction.REQUEST_EXCEPTION), comment, reasonCategory = "POLICY_EXCEPTION",
            evidenceRefs = evidence ?? await f.CurrentEvidenceAsync(sessionId),
            // As a reviewer would: every blocker the case shows, named.
            exceptedBlockers = excepted ?? await reviewer.BlockerIdsAsync(sessionId),
        });

    public static async Task<List<string>> BlockerIdsAsync(this HttpClient staff, Guid sessionId)
    {
        var context = await staff.GetFromJsonAsync<JsonElement>($"/api/reviews/{sessionId}/decision");
        return context.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("id").GetString()!).ToList();
    }

    /// <summary>Request by <paramref name="reviewer"/>, approval by a second reviewer. Returns the first refusal, or the approval.</summary>
    public static async Task<HttpResponseMessage> ApproveByExceptionAsync(this KycApiFactory f, HttpClient reviewer, Guid sessionId,
        string comment = ExceptionRationale)
    {
        var requested = await f.RequestExceptionAsync(reviewer, sessionId, comment);
        if (!requested.IsSuccessStatusCode) return requested;
        return await (await f.ApproverAsync()).ReviewAsync(sessionId, ReviewAction.APPROVE_EXCEPTION,
            evidence: await f.CurrentEvidenceAsync(sessionId));
    }
}

public sealed class PermitEveryException : Kyc.API.Services.Assurance.IExceptionEligibility
{
    public bool Permits(Kyc.API.Services.Validation.DetailFinding? finding) => true;
}

public sealed class OpenRoutingForTests : Kyc.API.Services.Identification.IRoutingFuse
{
    public IReadOnlyList<string> ClosedReasons(Kyc.API.Models.WorkflowSnapshot snapshot) => [];
}

/// <summary>For tests of what a routed journey does once it is open. Not for tests of the fuse.</summary>
public class RoutedFactory : KycApiFactory
{
    protected override bool RoutingOpened => true;
}

/// <summary>For tests of the mechanics around an exception, not of which blockers take one.</summary>
public sealed class ExceptionMechanicsFactory : KycApiFactory
{
    protected override bool ExceptionsUnrestricted => true;
}

/// <summary>Captures formatted log messages (including exception text) from the test host.</summary>
public sealed class LogSink : ILoggerProvider
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
    public IReadOnlyCollection<string> Lines => _lines;
    public string All => string.Join("\n", _lines);
    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);
    public void Dispose() { }

    private sealed class Sink(LogSink owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner._lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>The application host with the real task coordinator running (polling every 100 ms).</summary>
public sealed class TaskCoordinatorFactory : KycApiFactory
{
    public TaskCoordinatorFactory() : base(true) { }
    protected override bool PurgeOnDecision => false;
}

/// <summary>Keeps the evidence of finished sessions, for tests of encryption, access, deletion and masking that need it.</summary>
public sealed class RetainedEvidenceFactory : KycApiFactory
{
    protected override bool ExceptionsUnrestricted => true;

    protected override bool PurgeOnDecision => false;
}

/// <summary>Coordinator running and shadow image-quality enabled (Phase 2.6). Short timeouts so failure paths finish quickly.</summary>
public sealed class ShadowCoordinatorFactory : KycApiFactory
{
    public ShadowCoordinatorFactory() : base(true) { }
    protected override bool PurgeOnDecision => false;
    public Integration.ClaimGate Claims { get; } = new();
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.ConfigureDbContext<KycDbContext>(o => o.AddInterceptors(Claims)));
    }
    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["ShadowImageQuality:Enabled"] = "true",
        ["ShadowImageQuality:SubmissionRateLimit"] = "100",
        ["ShadowImageQuality:MaxAttempts"] = "3",
        ["ShadowImageQuality:TaskTimeoutSeconds"] = "2",
        ["Tasks:RecoveryIntervalSeconds"] = "1",
    };
}
