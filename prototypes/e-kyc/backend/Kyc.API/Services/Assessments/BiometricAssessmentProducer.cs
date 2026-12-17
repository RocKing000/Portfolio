using Kyc.API.Contracts.V1;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.FaceMatch;
using Kyc.API.Services.Liveness;
using Kyc.API.Services.Workflow;

namespace Kyc.API.Services.Assessments;

/// <summary>
/// The biometric questions, each answered on its own: was the head-movement challenge completed, was a presentation attack
/// looked for, was the capture stream examined for replay, and does the selfie match each document. None stands for another.
/// </summary>
public sealed class BiometricAssessmentProducer(ApprovedVerificationModels approved) : IAssessmentProducer
{
    public const string StreamRepeatCheck = "backend-frame-repeat", SequenceCheck = "local-sequence-signals";

    public Task<IReadOnlyList<AssessmentDraft>> ProduceAsync(CaseFacts facts, string correlationId, CancellationToken ct)
    {
        var selfie = facts.Selfie;
        var attempt = facts.Liveness;
        var drafts = new List<AssessmentDraft>
            { Challenge(facts, selfie, attempt), Spoken(selfie, attempt), Pad(selfie, attempt), Injection(selfie, attempt) };
        if (attempt?.SpokenSentence is not null) drafts.Add(Synchronisation(selfie, attempt));
        var supplied = facts.Documents.Where(d => d.Supplied).ToList();
        drafts.AddRange(supplied.Select(d => Portrait(facts, d)));
        drafts.AddRange(supplied.Select(d => Face(facts, selfie, d)));
        return Task.FromResult<IReadOnlyList<AssessmentDraft>>(drafts);
    }

    private static AssessmentDraft Draft(AssessmentType type, CapturedEvidence? selfie, LivenessAttempt? attempt) => new()
    {
        Type = type, Outcome = CheckOutcome.UNAVAILABLE, ReasonCode = "SELFIE_MISSING", Explanation = "No selfie was captured.",
        AttemptId = attempt?.Id, Evidence = selfie is null ? [] : [selfie.Id], ProcessedAt = attempt?.CompletedAt,
    };

    private static bool Earlier(CapturedEvidence? selfie, LivenessAttempt attempt) =>
        attempt.EvidenceId is { } taken && selfie is not null && taken != selfie.Id;

    private static AssessmentDraft Challenge(CaseFacts facts, CapturedEvidence? selfie, LivenessAttempt? attempt)
    {
        var draft = Draft(AssessmentType.ACTIVE_LIVENESS, selfie, attempt);
        if (facts.Results.Any(r => r.CheckType == CheckType.LIVENESS && r.IsMock))
            return draft with { Outcome = CheckOutcome.SIMULATED, ReasonCode = "SIMULATED_LIVENESS", Explanation = "The liveness result was simulated." };
        if (attempt is null)
            return selfie is null ? draft : draft with
            {
                ReasonCode = "CHALLENGE_NOT_PERFORMED", Explanation = "No head-movement challenge was performed for this selfie.",
                ReasonCategory = ReasonCategory.BIOMETRIC,
            };

        draft = draft with { MethodId = attempt.PolicyVersion, ConfigurationVersion = attempt.PolicyVersion, ReasonCategory = ReasonCategory.BIOMETRIC };
        // The server's policy judges what this detector observed; both are named. An attempt nothing observed names nothing.
        if (attempt.DetectorId is { } detector)
            draft = draft with
            {
                Provider = new ProviderRef { Provider = detector, Version = attempt.PolicyVersion, Simulated = false },
                Source = AssessmentSource.PROCESSING_SERVICE,
            };
        var reasons = attempt.ReasonCodesJson ?? "";
        AssessmentDraft Is(CheckOutcome outcome, string code, string explanation) =>
            draft with { Outcome = outcome, ReasonCode = code, Explanation = explanation };

        if (Earlier(selfie, attempt))
            return Is(CheckOutcome.INCONCLUSIVE, "ATTEMPT_OF_EARLIER_CAPTURE", "The last challenge belongs to an earlier selfie.");
        if (reasons.Contains(LivenessReasons.AssistedReview))
            return Is(CheckOutcome.UNAVAILABLE, "CHALLENGE_NOT_PERFORMED_ASSISTED",
                "The applicant asked for a person; no head-movement challenge was completed.");
        if (reasons.Contains(LivenessReasons.ServiceUnavailable))
            return Is(CheckOutcome.UNAVAILABLE, "SERVICE_UNAVAILABLE", "The analysis service could not answer.") with
            {
                ReasonCategory = ReasonCategory.SERVICE_FAILURE,
            };
        if (reasons.Contains(LivenessReasons.StepTimeout) || reasons.Contains(LivenessReasons.ChallengeExpired))
            return Is(CheckOutcome.INCONCLUSIVE, "CHALLENGE_TIMED_OUT", "The challenge was not finished in time.");
        // Completion is an interaction, never proof of liveness (decision D15), so this producer cannot report a pass.
        return attempt.ChallengeCompleted
            ? Is(CheckOutcome.INCONCLUSIVE, "CHALLENGE_COMPLETED",
                "The head-movement challenge was completed. That does not show that a live person was present, and no approved liveness detector exists.")
            : Is(CheckOutcome.FAILED, "CHALLENGE_NOT_COMPLETED", "The head-movement challenge was not completed.");
    }

    /// <summary>
    /// AD-3 requires that what the applicant said corresponds to the sentence issued. No recogniser exists, so this never passes:
    /// showing a sentence is not evidence that it was spoken.
    /// </summary>
    private static AssessmentDraft Spoken(CapturedEvidence? selfie, LivenessAttempt? attempt)
    {
        var draft = Draft(AssessmentType.SPOKEN_RESPONSE, selfie, attempt) with
        {
            Source = AssessmentSource.NONE, ReasonCategory = ReasonCategory.PROVIDER_UNAVAILABLE,
        };
        if (attempt?.SpokenSentence is not { } sentence)
            return selfie is null ? draft : draft with
            {
                ReasonCode = "NO_SENTENCE_ISSUED", Explanation = "No sentence was issued for this selfie, so no spoken response was checked.",
            };
        return draft with
        {
            ReasonCode = "SPOKEN_RESPONSE_NOT_CHECKED",
            Explanation = $"The applicant was asked to read: \"{sentence}\" No sound is recorded and nothing checks that it was read.",
        };
    }

    /// <summary>Recorded for the reader of the case. No decision requires it.</summary>
    private static AssessmentDraft Synchronisation(CapturedEvidence? selfie, LivenessAttempt attempt) =>
        Draft(AssessmentType.AUDIO_VIDEO_SYNC, selfie, attempt) with
        {
            Mandatory = false, ReasonCode = "NO_SYNCHRONISATION_CHECK", Explanation = "Nothing compares sound with picture.",
            Source = AssessmentSource.NONE, ReasonCategory = ReasonCategory.PROVIDER_UNAVAILABLE,
        };

    private AssessmentDraft Pad(CapturedEvidence? selfie, LivenessAttempt? attempt)
    {
        var draft = Draft(AssessmentType.PRESENTATION_ATTACK, selfie, attempt) with { ReasonCategory = ReasonCategory.PROVIDER_UNAVAILABLE };
        if (attempt is { PadSimulated: true })
            return draft with
            {
                Outcome = CheckOutcome.SIMULATED, ReasonCode = "SIMULATED_PAD", Explanation = "Synthetic test mode: no attack detection was performed.",
                Provider = new ProviderRef { Provider = "simulated-pad", Simulated = true },
            };
        var none = draft with
        {
            ReasonCode = "NO_APPROVED_PAD_PROVIDER", Source = AssessmentSource.NONE,
            Explanation = "No approved presentation-attack detection exists, so none was performed.",
        };
        if (attempt?.PadModelId is not { } model) return none;
        var provider = new ProviderRef { Provider = model, Model = model, Version = attempt.PadModelVersion, Simulated = false };
        draft = draft with
        {
            Provider = provider, MethodId = model, Source = AssessmentSource.PROCESSING_SERVICE, ConfigurationVersion = attempt.PadThresholdVersion,
        };
        if (!approved.Pad.Contains(model))
            return draft with { Outcome = CheckOutcome.UNSUPPORTED, ReasonCode = "PAD_MODEL_NOT_APPROVED", Explanation = "The detection model is not approved." };
        if (Earlier(selfie, attempt))
            return draft with { Outcome = CheckOutcome.INCONCLUSIVE, ReasonCode = "ATTEMPT_OF_EARLIER_CAPTURE", Explanation = "The result belongs to an earlier selfie." };
        if (attempt.Outcome == nameof(LivenessOutcome.SPOOF_SUSPECTED))
            return draft with
            {
                Outcome = CheckOutcome.FAILED, ReasonCode = "ATTACK_SUSPECTED", Explanation = "A presentation attack is suspected.",
                ReasonCategory = ReasonCategory.SUSPECTED_ATTACK,
            };
        return attempt.PadScore is { } score && attempt.PadMinimum is { } minimum && score >= minimum
            ? draft with { Outcome = CheckOutcome.PASSED, ReasonCode = "BONA_FIDE", Explanation = "The model reports a bona fide presentation.", ReasonCategory = null }
            : draft with { Outcome = CheckOutcome.INCONCLUSIVE, ReasonCode = "BELOW_MINIMUM", Explanation = "The result does not reach the minimum.", ReasonCategory = ReasonCategory.BIOMETRIC };
    }

    private static AssessmentDraft Injection(CapturedEvidence? selfie, LivenessAttempt? attempt)
    {
        var draft = Draft(AssessmentType.INJECTION_REPLAY, selfie, attempt);
        if (attempt?.InjectionSignals is not { } signals)
            return draft with
            {
                ReasonCode = "NOT_EXAMINED", Source = AssessmentSource.NONE, ReasonCategory = ReasonCategory.PROVIDER_UNAVAILABLE,
                Explanation = "The capture stream was not examined for replay or injection.",
            };
        var method = attempt.ProgressJson is null ? SequenceCheck : StreamRepeatCheck;
        draft = draft with
        {
            Provider = new ProviderRef { Provider = method, Version = "1", Simulated = false },
            MethodId = method + "@1", Source = method == SequenceCheck ? AssessmentSource.PROCESSING_SERVICE : AssessmentSource.BACKEND_RULES,
        };
        // Looking for repeats is not an injection detector (decision D16): finding nothing leaves the check unavailable.
        return signals.Length == 0
            ? draft with
            {
                Outcome = CheckOutcome.UNAVAILABLE, ReasonCode = "NO_APPROVED_INJECTION_DETECTOR", ReasonCategory = ReasonCategory.PROVIDER_UNAVAILABLE,
                Explanation = "No approved detector exists. Only identical repeated frames were looked for and none was found; virtual cameras and injected streams are not detected.",
            }
            : draft with
            {
                Outcome = CheckOutcome.INCONCLUSIVE, ReasonCode = "SIGNAL_DETECTED", ReasonCategory = ReasonCategory.SUSPECTED_ATTACK,
                Explanation = $"A replay or injection signal was found ({signals}). A person should examine this capture.",
            };
    }

    /// <summary>The latest measurement made of images this document still holds.</summary>
    private static DocumentPortrait? PortraitOf(CaseFacts facts, CaseDocument document) => facts.Portraits
        .Where(p => p.DocumentKey == document.Key && p.Pages() is { Count: > 0 } pages && pages.All(document.Pages.Values.Contains))
        .OrderByDescending(p => p.CreatedAt).FirstOrDefault();

    private static PortraitInputs Inputs(CaseDocument document, DocumentPortrait? portrait, Guid? source) => new()
    {
        PortraitRef = portrait?.Id.ToString(), SourceEvidenceRef = source?.ToString(),
        SourcePageKey = source is { } id && document.Pages.FirstOrDefault(p => p.Value == id).Key is { } side ? AssessmentSubjects.Page(side) : null,
        ExtractionConfigurationVersion = portrait?.ConfigurationVersion,
    };

    /// <summary>Was the holder photograph located on this document. Kept apart from reading, authenticity and matching.</summary>
    private static AssessmentDraft Portrait(CaseFacts facts, CaseDocument document)
    {
        var portrait = PortraitOf(facts, document);
        var draft = new AssessmentDraft
        {
            Type = AssessmentType.PORTRAIT_EXTRACTION, RequirementKey = document.Key, DocumentKind = document.Kind, Mandatory = false,
            Outcome = CheckOutcome.UNAVAILABLE, ReasonCode = "PORTRAIT_NOT_EXTRACTED", Source = AssessmentSource.NONE,
            Explanation = "The photograph on this document was not looked for.", ReasonCategory = ReasonCategory.BIOMETRIC,
            Evidence = [.. document.Pages.Values.Order()],
        };
        if (portrait is null) return draft;
        var source = portrait.PortraitEvidenceId;
        draft = draft with
        {
            Evidence = source is { } page ? [page] : portrait.Pages(), ProcessedAt = portrait.CreatedAt,
            Inputs = Inputs(document, portrait, source), MethodId = portrait.ConfigurationVersion,
            ConfigurationVersion = portrait.ConfigurationVersion, Source = AssessmentSource.PROCESSING_SERVICE,
            Provider = portrait.DetectorId is { } detector
                ? new ProviderRef { Provider = detector, Version = portrait.ExtractorVersion, Simulated = false } : null,
        };
        AssessmentDraft Is(CheckOutcome outcome, string code, string explanation, ReasonCategory? category = ReasonCategory.BIOMETRIC) =>
            draft with { Outcome = outcome, ReasonCode = code, Explanation = explanation, ReasonCategory = category };
        return Enum.Parse<PortraitStatus>(portrait.Status) switch
        {
            PortraitStatus.FOUND => Is(CheckOutcome.PASSED, "PORTRAIT_FOUND",
                "A photograph was located where this document type carries one. That does not show the document is genuine.", null),
            PortraitStatus.NOT_FOUND => Is(CheckOutcome.INCONCLUSIVE, FaceMatchReasons.PortraitNotFound, "No photograph was found on this document."),
            PortraitStatus.MULTIPLE_FACES => Is(CheckOutcome.INCONCLUSIVE, FaceMatchReasons.MultiplePortraitFaces,
                "More than one face was found, so which is the holder cannot be told."),
            PortraitStatus.POOR_QUALITY => Is(CheckOutcome.INCONCLUSIVE, FaceMatchReasons.PortraitQualityLow,
                $"The photograph was located but is not usable ({portrait.QualityCodes}).", ReasonCategory.CAPTURE_QUALITY),
            PortraitStatus.UNSUPPORTED_LAYOUT => Is(CheckOutcome.UNSUPPORTED, FaceMatchReasons.PortraitLayoutUnsupported,
                "The page is not laid out as this document type is expected to be. No other face was used instead.", ReasonCategory.UNSUPPORTED_CASE),
            PortraitStatus.UNREADABLE => Is(CheckOutcome.INCONCLUSIVE, FaceMatchReasons.ImageUnreadable,
                "The image could not be decoded.", ReasonCategory.CAPTURE_QUALITY),
            _ => Is(CheckOutcome.UNAVAILABLE, portrait.ReasonCode ?? FaceMatchReasons.ServiceUnavailable,
                "Processing failed, so the photograph was not looked for.", ReasonCategory.SERVICE_FAILURE),
        };
    }

    private static AssessmentDraft Face(CaseFacts facts, CapturedEvidence? selfie, CaseDocument document)
    {
        var draft = Draft(AssessmentType.FACE_MATCH, selfie, null) with
        {
            RequirementKey = document.Key, DocumentKind = document.Kind, Mandatory = document.Mandatory,
            ReasonCategory = ReasonCategory.BIOMETRIC, Evidence = [.. document.Pages.Values.Order(), .. selfie is null ? [] : new[] { selfie.Id }],
        };
        if (facts.Results.Any(r => r.CheckType == CheckType.FACE_MATCH && r.IsMock))
            return draft with { Outcome = CheckOutcome.SIMULATED, ReasonCode = "SIMULATED_FACE_MATCH", Explanation = "The face comparison was simulated." };
        var comparison = facts.Comparisons.FirstOrDefault(c => c.DocumentKey == document.Key);
        if (comparison is null)
            return draft with { ReasonCode = selfie is null ? "SELFIE_MISSING" : "NOT_COMPARED", Explanation = "The selfie was not compared with this document." };

        draft = draft with
        {
            MethodId = comparison.ModelId, ConfigurationVersion = comparison.ThresholdVersion ?? comparison.PolicyVersion,
            Provider = comparison.ModelId is { } model
                ? new ProviderRef { Provider = model, Model = model, Version = comparison.ModelVersion, Simulated = false } : null,
            Source = comparison.ModelId is null ? AssessmentSource.NONE : AssessmentSource.PROCESSING_SERVICE,
            ProcessedAt = comparison.CreatedAt, ReasonCode = comparison.ReasonCode,
            // Which photograph of which page was set against which selfie. References only; no image and no measurement of a face.
            Inputs = Inputs(document, facts.Portraits.FirstOrDefault(p => p.Id == comparison.PortraitId), comparison.DocumentEvidenceId) with
            {
                SelfieEvidenceRef = comparison.SelfieEvidenceId?.ToString(), LivenessAttemptId = facts.Liveness?.Id.ToString(),
            },
        };
        if (comparison.SelfieEvidenceId != selfie?.Id
            || (comparison.DocumentEvidenceId is { } compared && !document.Pages.Values.Contains(compared)))
            return draft with { Outcome = CheckOutcome.INCONCLUSIVE, ReasonCode = "COMPARISON_OF_EARLIER_CAPTURE", Explanation = "The comparison belongs to earlier images." };

        AssessmentDraft Is(CheckOutcome outcome, string explanation) => draft with { Outcome = outcome, Explanation = explanation };
        return Enum.Parse<ComparisonOutcome>(comparison.Outcome) switch
        {
            ComparisonOutcome.PASSED => Is(CheckOutcome.PASSED, "The selfie matches the portrait of this document.") with { ReasonCategory = null },
            ComparisonOutcome.BELOW_THRESHOLD => Is(CheckOutcome.FAILED, "The selfie does not match the portrait closely enough. A person decides; nothing is rejected on this alone."),
            ComparisonOutcome.NOT_APPLICABLE => Is(CheckOutcome.NOT_APPLICABLE, "This document carries no portrait to compare.") with { Mandatory = false, ReasonCategory = null },
            ComparisonOutcome.NO_PORTRAIT => Is(CheckOutcome.INCONCLUSIVE, "No portrait was found on this document."),
            ComparisonOutcome.UNAVAILABLE => Is(CheckOutcome.UNAVAILABLE, "The comparison could not be performed.") with { ReasonCategory = ReasonCategory.PROVIDER_UNAVAILABLE },
            _ => Is(CheckOutcome.INCONCLUSIVE, "The comparison could not decide."),
        };
    }
}
