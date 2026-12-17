using Kyc.API.Services.Identification;

namespace Kyc.Tests;

/// <summary>
/// A scripted stand-in for the identification service. It answers from byte 3 of a synthetic image, within what the request
/// permitted, the way the real service must. It identifies nothing: every answer is the test's, and results are labelled "scripted".
/// </summary>
public sealed class ScriptedIdentification : IIdentificationClient
{
    public const byte AadhaarFront = 1, AadhaarBack = 2, PanFront = 3, PassportInfo = 4, PassportAddress = 5, Unsure = 6, Down = 7, Garbage = 8;

    public Func<IdentifyInput, Task<IdentifyResult>>? Hook { get; set; }
    public List<IdentifyInput> Seen { get; } = [];

    public static byte[] Image(byte kind)
    {
        var b = ApiHelpers.Jpeg(); b[3] = kind; return b;
    }

    public async Task<IdentifyResult> IdentifyAsync(IdentifyInput input, CancellationToken ct = default)
    {
        lock (Seen) Seen.Add(input);
        if (Hook is not null) return await Hook(input);
        var kind = input.Image[3];
        IdentifyResult Ok(string type, string role) =>
            new() { Outcome = IdentifyOutcome.IDENTIFIED, DocumentType = type, PageRole = role, TypeBasis = "CLASSIFIER", Confidence = 1.0, Provider = "scripted" };
        var read = kind switch
        {
            AadhaarFront => ("AADHAAR", "FRONT"), AadhaarBack => ("AADHAAR", "BACK"), PanFront => ("PAN", "FRONT"),
            PassportInfo => ("PASSPORT", "INFO_PAGE"), PassportAddress => ("PASSPORT", "ADDRESS_PAGE"), _ => (null, null),
        };
        if (kind == Down) return IdentifyResult.Technical(IdentifyTechnicalFailure.UNAVAILABLE);
        if (kind == Unsure) return new() { Outcome = IdentifyOutcome.UNCERTAIN_TYPE };
        if (read.Item1 is null) return new() { Outcome = IdentifyOutcome.UNSUPPORTED_DOCUMENT };
        if (!input.PermittedRoles.TryGetValue(read.Item1, out var roles)) return new() { Outcome = IdentifyOutcome.NOT_ACCEPTED_BY_WORKFLOW, DocumentType = read.Item1 };
        if (input.Operation == IdentifyOperation.ADDITIONAL_PAGE)
            return read.Item1 != input.ExpectedForAdditionalPage!.DocumentType ? new() { Outcome = IdentifyOutcome.PAGE_TYPE_MISMATCH, DocumentType = read.Item1 }
                : read.Item2 != input.ExpectedForAdditionalPage.Role ? new() { Outcome = IdentifyOutcome.PAGE_ROLE_MISMATCH, DocumentType = read.Item1, PageRole = read.Item2 }
                : Ok(read.Item1, read.Item2!);
        if (!roles.Contains(read.Item2!)) return new() { Outcome = IdentifyOutcome.ROLE_NOT_IN_ROUTE, DocumentType = read.Item1, PageRole = read.Item2 };
        return read.Item2 != roles[0] ? new() { Outcome = IdentifyOutcome.PRIMARY_PAGE_REQUIRED, DocumentType = read.Item1, PageRole = read.Item2 } : Ok(read.Item1, read.Item2!);
    }
}
