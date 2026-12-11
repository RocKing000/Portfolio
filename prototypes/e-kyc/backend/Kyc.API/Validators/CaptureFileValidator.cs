namespace Kyc.API.Validators;

public sealed record ValidatedImage(byte[] Content, string ContentType, string Extension);

/// <summary>Validates uploaded captures by size and magic bytes (the client-supplied content type and name are not trusted).</summary>
public static class CaptureFileValidator
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    public const int MinBytes = 1024;

    public static async Task<ValidatedImage> ValidateAsync(IFormFile? file, long maxBytes, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            throw new RequestValidationException("file", "An image file is required.");
        if (file.Length > maxBytes)
            throw new RequestValidationException("file", $"Image exceeds the maximum size of {maxBytes / (1024 * 1024)} MB.");
        if (file.Length < MinBytes)
            throw new RequestValidationException("file", "Image is too small to be a camera capture.");

        using var ms = new MemoryStream((int)file.Length);
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        return Validate(bytes);
    }

    public static ValidatedImage Validate(byte[] bytes)
    {
        if (bytes.AsSpan().StartsWith(Jpeg)) return new(bytes, "image/jpeg", "jpg");
        if (bytes.AsSpan().StartsWith(Png)) return new(bytes, "image/png", "png");
        throw new RequestValidationException("file", "Only JPEG and PNG images are accepted.");
    }
}

/// <summary>Request input is invalid (HTTP 400).</summary>
public sealed class RequestValidationException : Exception
{
    public IReadOnlyDictionary<string, string[]> Errors { get; }

    public RequestValidationException(string field, string message) : base(message) =>
        Errors = new Dictionary<string, string[]> { [field] = [message] };

    public RequestValidationException(string message, IReadOnlyDictionary<string, string[]> errors) : base(message) =>
        Errors = errors;

    public RequestValidationException(IEnumerable<ValidationIssue> issues) : base("The configuration is invalid.") =>
        Errors = issues.GroupBy(i => i.Field).ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray());
}
