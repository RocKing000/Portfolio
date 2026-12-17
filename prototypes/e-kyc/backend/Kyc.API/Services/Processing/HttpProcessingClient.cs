using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.DTOs.Processing;
using Kyc.API.Interfaces;

namespace Kyc.API.Services.Processing;

public sealed class HttpProcessingClient(HttpClient http, ILogger<HttpProcessingClient> logger) : IProcessingClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<DocumentDetectionResponse> DetectDocumentAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentImageRequest, DocumentDetectionResponse>("api/v1/document/detect", r, r.RequestId, ct);

    public Task<DocumentClassificationResponse> ClassifyDocumentAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentImageRequest, DocumentClassificationResponse>("api/v1/document/classify", r, r.RequestId, ct);

    public Task<OcrResponse> ExtractTextAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentImageRequest, OcrResponse>("api/v1/document/ocr", r, r.RequestId, ct);

    public Task<MrzResponse> ReadMrzAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentImageRequest, MrzResponse>("api/v1/document/mrz", r, r.RequestId, ct);

    public Task<QrBarcodeResponse> ReadQrBarcodeAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentImageRequest, QrBarcodeResponse>("api/v1/document/qr", r, r.RequestId, ct);

    public Task<FraudDetectionResponse> DetectFraudAsync(DocumentImageRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentImageRequest, FraudDetectionResponse>("api/v1/document/fraud", r, r.RequestId, ct);

    public Task<FaceDetectionResponse> DetectFaceAsync(SingleImageRequest r, CancellationToken ct = default) =>
        PostAsync<SingleImageRequest, FaceDetectionResponse>("api/v1/face/detect", r, r.RequestId, ct);

    public Task<FaceMatchResponse> MatchFacesAsync(FaceMatchRequest r, CancellationToken ct = default) =>
        PostAsync<FaceMatchRequest, FaceMatchResponse>("api/v1/face/match", r, r.RequestId, ct);

    public Task<LivenessResponse> CheckLivenessAsync(SingleImageRequest r, CancellationToken ct = default) =>
        PostAsync<SingleImageRequest, LivenessResponse>("api/v1/face/liveness", r, r.RequestId, ct);

    public Task<LivenessAssessResponse> AssessLivenessAsync(LivenessAssessRequest r, CancellationToken ct = default) =>
        PostAsync<LivenessAssessRequest, LivenessAssessResponse>("api/v1/liveness/assess", r, r.RequestId, ct, rejectOn422: true);

    public Task<FaceMatchAssessResponse> AssessFaceMatchAsync(FaceMatchAssessRequest r, CancellationToken ct = default) =>
        PostAsync<FaceMatchAssessRequest, FaceMatchAssessResponse>("api/v1/facematch/assess", r, r.RequestId, ct, rejectOn422: true);

    public Task<CrossCheckResponse> CrossCheckDocumentsAsync(CrossCheckRequest r, CancellationToken ct = default) =>
        PostAsync<CrossCheckRequest, CrossCheckResponse>("api/v1/document/cross-check", r, r.RequestId, ct, rejectOn422: true);

    public Task<CaptureCheckResponse> CheckCaptureAsync(CaptureCheckRequest r, CancellationToken ct = default) =>
        PostAsync<CaptureCheckRequest, CaptureCheckResponse>("api/v1/capture/check", r, r.RequestId, ct, rejectOn422: true);

    public Task<DocumentAnalyzeResponse> AnalyzeDocumentAsync(DocumentAnalyzeRequest r, CancellationToken ct = default) =>
        PostAsync<DocumentAnalyzeRequest, DocumentAnalyzeResponse>("api/v1/document/analyze", r, r.RequestId, ct, rejectOn422: true);

    public async Task<DocumentCatalogueInfo?> GetDocumentCatalogueAsync(CancellationToken ct = default)
    {
        try
        {
            return await http.GetFromJsonAsync<DocumentCatalogueInfo>("api/v1/document/types", Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public async Task<ProcessingHealth?> GetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            return await http.GetFromJsonAsync<ProcessingHealth>("health", Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest request, string? requestId, CancellationToken ct,
        bool rejectOn422 = false)
        where TResponse : ProcessingResponse
    {
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync(path, request, Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Processing service unreachable for {Path} (request {RequestId}): {Error}", path, requestId, ex.Message);
            throw new ProcessingUnavailableException("The processing service is unavailable. Please retry shortly.", ex);
        }

        using (response)
        {
            if (rejectOn422 && (int)response.StatusCode == 422)
            {
                var reason = "INVALID_IMAGE";
                try
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String) reason = r.GetString()!;
                }
                catch (JsonException) { /* keep the generic reason */ }
                logger.LogInformation("Processing call {Path} rejected the image: {Reason} (request {RequestId})", path, reason, requestId);
                throw new ProcessingRejectedException(reason, "The image could not be processed.");
            }
            if (!response.IsSuccessStatusCode)
            {
                // Body may describe the error; it never contains image data (the service does not echo input).
                var body = await response.Content.ReadAsStringAsync(ct);
                logger.LogWarning("Processing call {Path} failed with {Status} (request {RequestId}): {Body}",
                    path, (int)response.StatusCode, requestId, body.Length > 300 ? body[..300] : body);
                throw new ProcessingUnavailableException($"The processing service rejected the request ({(int)response.StatusCode}).");
            }

            var result = await response.Content.ReadFromJsonAsync<TResponse>(Json, ct)
                ?? throw new ProcessingUnavailableException("The processing service returned an empty response.");
            logger.LogInformation("Processing call {Path} -> {Status} in {Ms}ms (mock={IsMock}, request {RequestId})",
                path, result.Status, result.ProcessingTimeMs, result.IsMock, requestId);
            return result;
        }
    }
}
