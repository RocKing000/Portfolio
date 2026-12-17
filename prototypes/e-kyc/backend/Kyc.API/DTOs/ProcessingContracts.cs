namespace Kyc.API.DTOs.Processing;

// Strongly typed mirror of the Python processing service contracts (ai-engine/app/schemas/contracts.py).
// JSON is camelCase; enums are exchanged as strings.

public sealed record ImagePayload(string ContentBase64, string ContentType);

public sealed record DocumentImageRequest(
    string? RequestId, ImagePayload Image, string Scenario, string? DocumentTypeHint = null, string Side = "FRONT");

public sealed record SingleImageRequest(string? RequestId, ImagePayload Image, string Scenario);

public sealed record FaceMatchRequest(string? RequestId, ImagePayload DocumentImage, ImagePayload SelfieImage, string Scenario);

public sealed record CaptureCheckRequest(string? RequestId, ImagePayload Image, string Kind, string? DocumentType, bool PrimarySide);

public sealed record CaptureCheckResponse : ProcessingResponse
{
    public bool Ready { get; init; }
    public List<string> Issues { get; init; } = [];
    public string? DetectedType { get; init; }
}

public abstract record ProcessingResponse
{
    public string Status { get; init; } = "";
    public bool IsMock { get; init; }
    public string Provider { get; init; } = "";
    public int ProcessingTimeMs { get; init; }
    public List<string> Warnings { get; init; } = [];
    public bool Succeeded => Status == "SUCCESS";

    /// <summary>The service says it has no way to do this now (UNAVAILABLE) or for this case at all (UNSUPPORTED).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Unavailable => Status is "UNAVAILABLE" or "UNSUPPORTED";

    /// <summary>
    /// No answer to judge: unavailable, unsupported, or (from a real provider) failed or an unknown status. The other fields are
    /// then meaningless and must never be read as a pass or held against the applicant.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NotAnswered => Unavailable || !IsMock && Status is not ("SUCCESS" or "LOW_CONFIDENCE" or "SIMULATED");
}

public sealed record ImageQuality(int Width, int Height, double Brightness, double Contrast, bool IsAcceptable, List<string> Issues);

public sealed record DocumentDetectionResponse : ProcessingResponse
{
    public bool DocumentDetected { get; init; }
    public List<List<int>> Corners { get; init; } = [];
    public ImageQuality? Quality { get; init; }
}

public sealed record DocumentClassificationResponse : ProcessingResponse
{
    public string DocumentType { get; init; } = "UNKNOWN";
    public string Side { get; init; } = "FRONT";
    public double Confidence { get; init; }
}

public sealed record OcrResponse : ProcessingResponse
{
    public string DocumentType { get; init; } = "UNKNOWN";
    public string Side { get; init; } = "FRONT";
    public Dictionary<string, string> ExtractedData { get; init; } = [];
    public Dictionary<string, double> Confidence { get; init; } = [];
}

public sealed record MrzResponse : ProcessingResponse
{
    public bool MrzDetected { get; init; }
    public List<string> Lines { get; init; } = [];
    public Dictionary<string, string> Fields { get; init; } = [];
    public bool? ChecksumValid { get; init; }
}

public sealed record QrBarcodeResponse : ProcessingResponse
{
    public bool CodeDetected { get; init; }
    public string? Symbology { get; init; }
    public Dictionary<string, string> Payload { get; init; } = [];
}

public sealed record FraudSignal(string Code, string Severity, string Description);

public sealed record FraudDetectionResponse : ProcessingResponse
{
    public double RiskScore { get; init; }
    public string RiskLevel { get; init; } = "LOW";
    public List<FraudSignal> Signals { get; init; } = [];
}

public sealed record FaceBox(int X, int Y, int Width, int Height);

public sealed record FaceDetectionResponse : ProcessingResponse
{
    public int FaceCount { get; init; }
    public List<FaceBox> Faces { get; init; } = [];
    public double Confidence { get; init; }
    public ImageQuality? Quality { get; init; }
}

public sealed record FaceMatchResponse : ProcessingResponse
{
    public double Similarity { get; init; }
    public bool IsMatch { get; init; }
    public double ReferenceThreshold { get; init; }
}

public sealed record LivenessResponse : ProcessingResponse
{
    public double LivenessScore { get; init; }
    public bool IsLive { get; init; }
    public string Method { get; init; } = "";
}

// Phase 3: liveness observations
// POST /api/v1/liveness/assess returns MEASUREMENTS only (liveness-observation/1.0). It carries no outcome: the backend decides.

public sealed record LivenessAssessRequest(string? RequestId, List<ImagePayload> Frames, List<string>? ExpectedChallenge);

public sealed record LivenessFrameObservation(
    int Index, int FaceCount, double? DetectorScore, double? FaceAreaRatio, double? CentreOffsetX, double? CentreOffsetY,
    double? YawIndex, double? RollDeg, double? Brightness, double? GlareRatio, double? Sharpness, List<string> Issues, double? PadScore,
    double? EyeOpenness = null);

public sealed record LivenessChallengeStep(string Step, bool Observed, int FramesMatched);

public sealed record LivenessPadInfo(bool Available, string? Reason, string? ModelId, string? ModelVersion);

public sealed record LivenessAssessResponse : ProcessingResponse
{
    public string SchemaVersion { get; init; } = "";
    public Dictionary<string, object?> Detector { get; init; } = [];
    public LivenessPadInfo Pad { get; init; } = new(false, "PAD_MODEL_NOT_INSTALLED", null, null);
    public List<LivenessFrameObservation> Frames { get; init; } = [];
    public List<LivenessChallengeStep> ChallengeSteps { get; init; } = [];
    public Dictionary<string, int> Timings { get; init; } = [];
    /// <summary>The attack-detection and replay answers about these frames, in the shared contract shapes.</summary>
    public Kyc.API.Contracts.V1.PadAssessment? PadAssessment { get; init; }
    public Kyc.API.Contracts.V1.InjectionAssessment? InjectionAssessment { get; init; }
}

// POST /api/v1/document/cross-check. Holds names and dates of birth: never serialised into audit, events or logs.
public sealed record CrossCheckField(string Name, string? Value, string Status);

public sealed record CrossCheckDocument(string DocumentRef, string DocumentType, bool IsMock, List<CrossCheckField> Fields);

public sealed record CrossCheckRequest(string? RequestId, List<CrossCheckDocument> Documents);

public sealed record CrossCheckFieldResult(string CanonicalKey, string Outcome, List<string> Reasons,
    List<string> ComparedDocumentRefs, List<string> UncomparedDocumentRefs, string Explanation);

public sealed record CrossCheckResponse : ProcessingResponse
{
    public string Outcome { get; init; } = "";
    public string Explanation { get; init; } = "";
    public string Layer { get; init; } = "";
    public string RouteId { get; init; } = "";
    public string RouteVersion { get; init; } = "";
    public List<CrossCheckFieldResult> Fields { get; init; } = [];
}

public sealed record ProcessingHealth(string Status, string Service, string Version, string Mode, OcrReadinessInfo? Ocr = null, QualityVersionInfo? Quality = null);

/// <summary>Which image-quality implementation and thresholds the processing service applies (additive /health field, Phase 2.6).</summary>
public sealed record QualityVersionInfo(string Implementation, string ConfigVersion);

// Phase 2: document analysis (real OCR)
// POST /api/v1/document/analyze. The response carries full identifier values for PAN / passport / DL / EPIC
// (Aadhaar only ever arrives masked). It must never be serialised into ResultJson, events, audit or logs:
// DocumentOcrService masks it and stores full identifiers only in encrypted form.

public sealed record AnalyzeImage(string Side, ImagePayload Image);

public sealed record DocumentAnalyzeRequest(string? RequestId, string? DocumentTypeHint, List<AnalyzeImage> Images, string Scenario,
    bool IncludeText = false);

public sealed record OcrFieldResult(
    string Name, string Label, string? Value, double OcrConfidence, double ExtractionConfidence, string Band,
    string ValidationStatus, string? ValidationCode, bool Required, string Sensitivity, string? Side,
    // Schema 1.2
    string CanonicalKey = "", string? Status = null, string? Source = null, string? Reconciliation = null,
    List<OcrCandidateResult>? Candidates = null, List<string>? Notes = null);

/// <summary>One source's reading of a field (passport VIZ or MRZ). Carries full values: never serialise it into results, events or logs.</summary>
public sealed record OcrCandidateResult(string Source, string? Value, string Status);

public sealed record OcrTextLineResult(int Order, string Text, string MaskedText, double Score, List<double> Box);

public sealed record OcrPageTextResult(string Side, List<OcrTextLineResult> Lines);

public sealed record OcrImageQuality(int Width, int Height, double Brightness, double Contrast, double Sharpness, List<string> Issues);

public sealed record OcrSideReport(string Side, OcrImageQuality Quality, bool BoundaryFound, int Rotation, List<string> PreprocessingSteps, int LineCount);

public sealed record OcrEngineInfo(string Name, string Version, string Model);

/// <summary>Expiry decision of the processing service (rule R1). Status: VALID | EXPIRED | UNRESOLVED.</summary>
public sealed record OcrExpiryInfo(string Field, string Rule, string Status, string Code, string EvaluatedOn, string TimeZone);

public sealed record DocumentAnalyzeResponse : ProcessingResponse
{
    public string SchemaVersion { get; init; } = "";
    public string CatalogueVersion { get; init; } = "";
    public string RegistryVersion { get; init; } = "";
    /// <summary>Optional-field uncertainty (codes only): recorded, never blocking.</summary>
    public List<string> FieldNotes { get; init; } = [];
    /// <summary>Recognised text per page, only when requested. Encrypted before it is stored.</summary>
    public List<OcrPageTextResult> Pages { get; init; } = [];
    public string? DocumentType { get; init; }
    public double ClassificationConfidence { get; init; }
    /// <summary>PROCEED | MANUAL_REVIEW | RETRY | REJECT (schema 1.1: an established expired driving licence)</summary>
    public string RecommendedAction { get; init; } = "RETRY";
    public string? PrimaryIdentifierField { get; init; }
    public List<OcrFieldResult> Fields { get; init; } = [];
    public List<string> ReviewReasons { get; init; } = [];
    public List<string> RetryReasons { get; init; } = [];
    public List<string> RejectReasons { get; init; } = [];
    /// <summary>Only for documents with a catalogue expiry rule (driving licence). Carries no date.</summary>
    public OcrExpiryInfo? Expiry { get; init; }
    public List<OcrSideReport> Sides { get; init; } = [];
    public Dictionary<string, int> Timings { get; init; } = [];
    public Dictionary<string, double> Thresholds { get; init; } = [];
    public OcrEngineInfo Engine { get; init; } = new("", "", "");
}

/// <summary>
/// Value-free summary of an analysis, the only form of OCR output written to <c>VerificationResults.ResultJson</c>.
/// </summary>
public sealed record OcrSummaryResponse : ProcessingResponse
{
    public Guid OcrResultId { get; init; }
    public string SchemaVersion { get; init; } = "";
    public string CatalogueVersion { get; init; } = "";
    public string MaskingPolicyVersion { get; init; } = "";
    public string? DocumentType { get; init; }
    public double ClassificationConfidence { get; init; }
    public string RecommendedAction { get; init; } = "";
    public int FieldCount { get; init; }
    public List<string> ReviewReasons { get; init; } = [];
    public List<string> RetryReasons { get; init; } = [];
    public List<string> RejectReasons { get; init; } = [];
    public string? ExpiryStatus { get; init; }
    public string? ExpiryCode { get; init; }
    public Dictionary<string, int> Timings { get; init; } = [];
    public string Engine { get; init; } = "";
}

public sealed record OcrReadinessInfo(
    string Engine, string Version, bool IsMock, string State, bool? ModelFilesPresent, string? Error,
    string CatalogueVersion, string SchemaVersion, int MaxConcurrency, double TimeoutSeconds);

public sealed record CatalogueFieldInfo(string Name, string Label, string Type, bool Required, string Sensitivity, string Validator);

public sealed record CatalogueExpiryRule(string Field, string Rule, string OnExpired);

public sealed record CatalogueDocumentInfo(string Id, string DisplayName, string PrimaryIdentifier, List<CatalogueFieldInfo> Fields,
    CatalogueExpiryRule? Expiry = null);

public sealed record DocumentCatalogueInfo(string Version, Dictionary<string, double> Thresholds, List<CatalogueDocumentInfo> Documents);

// Phase 4: passport portrait + selfie observations
// POST /api/v1/facematch/assess returns MEASUREMENTS only (face-match-observation/1.1): no decision, embedding, landmark or crop.

public sealed record FaceMatchAssessRequest(string? RequestId, string DocumentType, List<ImagePayload> DocumentPages, ImagePayload? Selfie);

public sealed record PortraitObservation(
    int PageIndex, bool Decoded, bool PageRectified, int RotationDeg, int? PageWidth, int? PageHeight, int FacesTotal, int FacesInPhotoRegion,
    bool PortraitFound, double? DetectorScore, int? FaceWidthPx, double? FaceHeightRatio, double? Sharpness, double? Brightness,
    double? GlareRatio, double? RollDeg, List<string> Issues,
    // The type rule used, its version, and where the photograph is on the rectified upright page (x, y, width, height).
    string? Profile = null, string? ProfileVersion = null, List<double>? Region = null);

public sealed record FaceMatchEmbedderInfo(bool Available, string? Reason, string? ModelId, string? ModelVersion);

public sealed record FaceMatchAssessResponse : ProcessingResponse
{
    public string SchemaVersion { get; init; } = "";
    public Dictionary<string, object?> Detector { get; init; } = [];
    public FaceMatchEmbedderInfo Embedder { get; init; } = new(false, "MODEL_NOT_INSTALLED", null, null);
    public List<PortraitObservation> Pages { get; init; } = [];
    public LivenessFrameObservation? Selfie { get; init; }
    /// <summary>Hashes of the bytes that were measured; the backend refuses a response that names other images.</summary>
    public List<string> DocumentSha256 { get; init; } = [];
    public string? SelfieSha256 { get; init; }
    /// <summary>Cosine similarity from an approved model, otherwise null.</summary>
    public double? Similarity { get; init; }
    public Dictionary<string, int> Timings { get; init; } = [];
}
