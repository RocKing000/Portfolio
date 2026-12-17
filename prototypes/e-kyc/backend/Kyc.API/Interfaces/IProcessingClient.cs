using Kyc.API.DTOs.Processing;

namespace Kyc.API.Interfaces;

/// <summary>
/// Gateway to the Python processing service. Phase 1 talks to mock providers; the
/// contract stays the same when real implementations replace them.
/// </summary>
public interface IProcessingClient
{
    Task<DocumentDetectionResponse> DetectDocumentAsync(DocumentImageRequest request, CancellationToken ct = default);
    Task<DocumentClassificationResponse> ClassifyDocumentAsync(DocumentImageRequest request, CancellationToken ct = default);
    Task<OcrResponse> ExtractTextAsync(DocumentImageRequest request, CancellationToken ct = default);
    Task<MrzResponse> ReadMrzAsync(DocumentImageRequest request, CancellationToken ct = default);
    Task<QrBarcodeResponse> ReadQrBarcodeAsync(DocumentImageRequest request, CancellationToken ct = default);
    Task<FraudDetectionResponse> DetectFraudAsync(DocumentImageRequest request, CancellationToken ct = default);
    Task<FaceDetectionResponse> DetectFaceAsync(SingleImageRequest request, CancellationToken ct = default);
    Task<FaceMatchResponse> MatchFacesAsync(FaceMatchRequest request, CancellationToken ct = default);
    Task<LivenessResponse> CheckLivenessAsync(SingleImageRequest request, CancellationToken ct = default);
    /// <summary>Phase 3: measurements for a set of liveness frames. Throws <see cref="ProcessingRejectedException"/> for
    /// unusable frames (422) and <see cref="ProcessingUnavailableException"/> when the service/detector is unavailable.</summary>
    Task<LivenessAssessResponse> AssessLivenessAsync(LivenessAssessRequest request, CancellationToken ct = default);
    /// <summary>Phase 4: passport-portrait localisation and selfie measurements (no decision, no similarity). Throws
    /// <see cref="ProcessingRejectedException"/> for unusable images (422) and <see cref="ProcessingUnavailableException"/> otherwise.</summary>
    Task<FaceMatchAssessResponse> AssessFaceMatchAsync(FaceMatchAssessRequest request, CancellationToken ct = default);
    /// <summary>Automatic capture: is this one frame good enough to upload? Nothing is stored or verified by this call.</summary>
    /// <summary>Whether the documents of one case agree. Consistency only, never authenticity.</summary>
    Task<CrossCheckResponse> CrossCheckDocumentsAsync(CrossCheckRequest request, CancellationToken ct = default);
    Task<CaptureCheckResponse> CheckCaptureAsync(CaptureCheckRequest request, CancellationToken ct = default);
    Task<ProcessingHealth?> GetHealthAsync(CancellationToken ct = default);

    /// <summary>Phase 2: real OCR + field extraction for one or two sides (one OCR pass per image).
    /// Throws <see cref="ProcessingRejectedException"/> when the image itself is unusable (HTTP 422).</summary>
    Task<DocumentAnalyzeResponse> AnalyzeDocumentAsync(DocumentAnalyzeRequest request, CancellationToken ct = default);

    /// <summary>The processing service's document catalogue (read-only); null when unreachable.</summary>
    Task<DocumentCatalogueInfo?> GetDocumentCatalogueAsync(CancellationToken ct = default);
}

/// <summary>The processing service could not be reached or returned an unusable response (HTTP 503).</summary>
public sealed class ProcessingUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The processing service refused the image itself (e.g. too dark, unreadable); retrying the same image will
/// not help, a new capture will. <see cref="Reason"/> is a machine-readable code without image content.</summary>
public sealed class ProcessingRejectedException(string reason, string message) : Exception(message)
{
    public string Reason { get; } = reason;
}
