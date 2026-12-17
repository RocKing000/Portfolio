using Kyc.API.Entities;
using Kyc.API.Models;

namespace Kyc.API.Services.Workflow;

/// <summary>The factory-default configuration of the six fixed stations.</summary>
public static class DefaultWorkflow
{
    public const string Code = "STANDARD_KYC";
    public const string Name = "Standard Camera KYC";

    public static IReadOnlyList<StationSnapshot> Stations { get; } =
    [
        new(StationKey.SESSION_INITIALIZATION, 1, "Session Initialization",
            "Allow camera access when your browser asks. Make sure you are in a well-lit place.",
            true, CaptureType.NONE, false, false, false, false, false, 0.75m, 0.75m, 1, 300, FailureAction.FAIL_SESSION, false),
        new(StationKey.DOCUMENT_CAPTURE, 2, "Document Capture",
            "Place your identity document inside the frame. Avoid glare and keep all four corners visible.",
            true, CaptureType.DOCUMENT, true, false, false, false, false, 0.75m, 0.75m, 2, 600, FailureAction.FAIL_SESSION, false),
        new(StationKey.DOCUMENT_VERIFICATION, 3, "Document Verification",
            "We are reading and checking your document. This takes a few seconds.",
            true, CaptureType.NONE, false, true, true, false, false, 0.75m, 0.75m, 2, 120, FailureAction.MANUAL_REVIEW, false),
        new(StationKey.SELFIE_CAPTURE, 4, "Selfie Capture",
            "Look straight at the camera and keep your face inside the oval. Remove glasses or hats if possible.",
            true, CaptureType.SELFIE, false, false, false, false, false, 0.75m, 0.75m, 2, 300, FailureAction.FAIL_SESSION, false),
        new(StationKey.BIOMETRIC_VERIFICATION, 5, "Biometric Verification",
            "We are checking your selfie. Your face is not compared with your document photo.",
            true, CaptureType.NONE, false, false, false, false, true, 0.80m, 0.75m, 2, 120, FailureAction.MANUAL_REVIEW, false),
        new(StationKey.VERIFICATION_RESULT, 6, "Verification Result",
            "Your demo verification result is ready.",
            true, CaptureType.NONE, false, false, false, false, false, 0.75m, 0.75m, 0, 120, FailureAction.FAIL_SESSION, false),
    ];

    /// <summary>
    /// Owner decision D21: the applicant chooses and submits one of Aadhaar, PAN or passport. Seeded as a published workflow that
    /// is NOT the default; switching the default waits for the transition gates.
    /// </summary>
    public const string OneDocumentCode = "ONE_IDENTITY_DOCUMENT";
    public const string OneDocumentName = "One identity document (Aadhaar, PAN or passport)";
    public const string OneDocumentGroup = "IDENTITY";

    public static IReadOnlyList<RequirementSnapshot> OneDocumentRequirements { get; } =
    [
        Choice("AADHAAR_ID", "Aadhaar card", RequiredDocumentType.AADHAAR, 1, ("FRONT", "Front"), ("BACK", "Back")),
        Choice("PAN_ID", "PAN card", RequiredDocumentType.PAN, 2, ("FRONT", "Front")),
        Choice("PASSPORT_ID", "Indian passport", RequiredDocumentType.PASSPORT, 3, ("INFO_PAGE", "Photo page"), ("ADDRESS_PAGE", "Address page")),
    ];

    private static RequirementSnapshot Choice(string key, string name, RequiredDocumentType type, int order, params (string Key, string Label)[] sides) =>
        new(key, name, type, true, order, null, OneDocumentGroup, null, null, true, 3, type.ToString(), [], "STANDARD",
            sides.Select((s, i) => new RequirementSideSnapshot(s.Key, s.Label, null, i + 1, true)).ToList());

    public static WorkflowStation ToEntity(StationSnapshot s) => new()
    {
        Id = Guid.NewGuid(),
        StationKey = s.Key,
        Sequence = (int)s.Key,
        Configuration = ApplyTo(new StationConfiguration { Id = Guid.NewGuid(), Title = s.Title, Instructions = s.Instructions }, s),
    };

    public static StationConfiguration ApplyTo(StationConfiguration c, StationSnapshot s)
    {
        c.Title = s.Title.Trim();
        c.Instructions = s.Instructions.Trim();
        c.IsEnabled = s.IsEnabled;
        c.CaptureType = s.CaptureType;
        c.RequireBackSide = s.RequireBackSide;
        c.OcrEnabled = s.OcrEnabled;
        c.FraudCheckEnabled = s.FraudCheckEnabled;
        c.FaceMatchEnabled = s.FaceMatchEnabled;
        c.LivenessEnabled = s.LivenessEnabled;
        c.MinConfidence = s.MinConfidence;
        c.LivenessThreshold = s.LivenessThreshold;
        c.MaxRetries = s.MaxRetries;
        c.TimeoutSeconds = s.TimeoutSeconds;
        c.FailureAction = s.FailureAction;
        c.AlwaysRequireManualReview = s.AlwaysRequireManualReview;
        return c;
    }

    public static StationSnapshot ToSnapshot(WorkflowStation st)
    {
        var c = st.Configuration;
        return new(st.StationKey, st.Sequence, c.Title, c.Instructions, c.IsEnabled, c.CaptureType, c.RequireBackSide,
            c.OcrEnabled, c.FraudCheckEnabled, c.FaceMatchEnabled, c.LivenessEnabled, c.MinConfidence, c.LivenessThreshold,
            c.MaxRetries, c.TimeoutSeconds, c.FailureAction, c.AlwaysRequireManualReview);
    }

    public static WorkflowSnapshot ToSnapshot(WorkflowVersion v) => new(
        v.Id, v.VersionNumber, v.WorkflowDefinition.Code, v.WorkflowDefinition.Name,
        v.Stations.OrderBy(s => s.Sequence).Select(ToSnapshot)
            .Select(s => s.Key == StationKey.DOCUMENT_CAPTURE ? s with { PanFrontOnly = true } : s).ToList(),
        v.RoutingMode == RoutingModes.IdentifyAndRoute ? 3 : 2,
        v.UsesRequirements ? v.Requirements.OrderBy(r => r.DisplayOrder).Select(ToSnapshot).ToList() : null,
        v.RoutingMode, v.CompatibilityContract);

    /// <summary>
    /// ONE_IDENTITY_DOCUMENT v2: one requirement, no chooser. The applicant submits a page; the server identifies it and the
    /// route (Aadhaar front and back, PAN, passport info and address pages) is taken from <c>RouteCatalogue</c>. Published only
    /// through the audited admin path; never seeded over an existing install.
    /// </summary>
    public const string IdentityRequirementKey = "IDENTITY_DOCUMENT";
    public static RequirementSnapshot IdentityRequirement { get; } = new(IdentityRequirementKey, "Identity document", RequiredDocumentType.ANY_SUPPORTED,
        true, 1, null, null, null, null, true, 3, RequiredDocumentType.ANY_SUPPORTED.ToString(), [], "STANDARD",
        [new RequirementSideSnapshot(RoutingModes.AnyPage, "Identity document", null, 1, true)]);

    public static RequirementSnapshot ToSnapshot(WorkflowDocumentRequirement r) => new(
        r.Key, r.Name, r.DocumentType, r.IsRequired, r.DisplayOrder, r.Instructions, r.AlternativeGroup, r.MinOcrConfidence,
        r.MinImageQuality, r.RecaptureAllowed, r.MaxAttempts, r.OcrProfile,
        string.IsNullOrWhiteSpace(r.RequiredFieldsJson) ? [] : System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.RequiredFieldsJson) ?? [],
        r.ValidationPolicy,
        r.Sides.OrderBy(x => x.Sequence).Select(x => new RequirementSideSnapshot(x.SideKey, x.Label, x.Instruction, x.Sequence, x.IsRequired)).ToList());

    public static WorkflowDocumentRequirement ToEntity(RequirementSnapshot r) => new()
    {
        Id = Guid.NewGuid(), Key = r.Key, Name = r.Name, DocumentType = r.DocumentType, IsRequired = r.IsRequired,
        DisplayOrder = r.DisplayOrder, Instructions = r.Instructions, AlternativeGroup = r.AlternativeGroup,
        MinOcrConfidence = r.MinOcrConfidence, MinImageQuality = r.MinImageQuality, RecaptureAllowed = r.RecaptureAllowed,
        MaxAttempts = r.MaxAttempts, OcrProfile = r.OcrProfile,
        RequiredFieldsJson = r.RequiredFields.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(r.RequiredFields),
        ValidationPolicy = r.ValidationPolicy,
        Sides = r.Sides.Select(x => new WorkflowRequirementSide
        {
            Id = Guid.NewGuid(), SideKey = x.SideKey, Label = x.Label, Instruction = x.Instruction, Sequence = x.Sequence, IsRequired = x.IsRequired,
        }).ToList(),
    };
}
