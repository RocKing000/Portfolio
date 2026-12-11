using System.Text.Json;
using System.Text.RegularExpressions;
using Kyc.API.DTOs.Processing;

namespace Kyc.API.Services.Ocr;

/// <summary>Stored form of recognised full text. Serialised, then encrypted; never logged and never put in an event or audit record.</summary>
public sealed record StoredTextLine(int Order, string Text, double Score, List<double> Box);
public sealed record StoredTextPage(string Side, List<StoredTextLine> Lines);
public sealed record StoredCandidate(string Field, string Source, string? Value, string Status);
public sealed record StoredText(List<StoredTextPage> Pages, List<StoredCandidate> Candidates);

public static partial class OcrFullText
{
    public const string MaskedPurpose = "text:masked";
    public const string UnmaskedPurpose = "text:unmasked";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Second line of defence behind the processing service: no 12-digit run of an Aadhaar document is ever stored.</summary>
    public static string GuardAadhaar(string? documentType, string text) =>
        documentType == "AADHAAR" || text.Contains("AADHAAR", StringComparison.OrdinalIgnoreCase)
            ? AadhaarNumber().Replace(text, m => "XXXX XXXX " + m.Value[^4..])
            : text;

    public static StoredText Build(string? documentType, IEnumerable<OcrPageTextResult> pages, bool masked,
        IEnumerable<StoredCandidate> candidates) =>
        new(pages.Select(p => new StoredTextPage(p.Side, p.Lines.Select(l =>
                new StoredTextLine(l.Order, GuardAadhaar(documentType, masked ? l.MaskedText : l.Text), l.Score, l.Box)).ToList())).ToList(),
            candidates.ToList());

    [GeneratedRegex(@"(?<![0-9])[0-9]{4}[ \-.]?[0-9]{4}[ \-.]?[0-9]{4}(?![0-9])")]
    private static partial Regex AadhaarNumber();
}
