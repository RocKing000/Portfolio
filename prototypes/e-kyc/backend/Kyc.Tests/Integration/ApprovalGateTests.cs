using System.Net.Http.Json;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Workflow;
using Microsoft.Extensions.DependencyInjection;

namespace Kyc.Tests.Integration;

/// <summary>
/// Automated approval fails closed. These tests use the gate the product registers; the "approved" model ids below exist only
/// here, to show which single missing or unsound piece of evidence stops an otherwise complete case.
/// </summary>
public sealed class ApprovalGateTests(KycApiFactory factory) : IClassFixture<KycApiFactory>, IAsyncLifetime
{
    // Legacy compatibility set: these cases are built by hand in the shape of a single-document session. A requirement session is
    // covered by the last test of this class and by the assessment and requirement tests.
    public Task InitializeAsync() => factory.UseLegacyWorkflowAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static readonly ApprovedVerificationModels TestOnly =
        new(new HashSet<string> { "test-pad" }, new HashSet<string> { "test-face" })
        {
            Liveness = new HashSet<string> { "test-challenge" }, Injection = new HashSet<string> { "test-injection" },
            SpokenResponse = new HashSet<string> { "test-speech" },
        };

    private sealed class Case
    {
        public required VerificationResult Ocr, Pad, Face;
        public required CapturedEvidence Selfie, Front;
        public required LivenessAttempt Live;
        public required FaceComparison Comparison;
    }

    /// <summary>Everything a real pass would need, in the change tracker only (nothing is saved).</summary>
    private static Case Complete(KycDbContext db, Guid session)
    {
        VerificationResult Result(CheckType type, StationKey station) => new()
        {
            Id = Guid.NewGuid(), KycSessionId = session, Station = station, CheckType = type, Status = CheckStatus.PASSED,
            IsMock = false, IsCurrent = true, CreatedAt = DateTimeOffset.UtcNow,
        };
        var selfie = new CapturedEvidence
        {
            Id = Guid.NewGuid(), KycSessionId = session, EvidenceType = EvidenceType.SELFIE, StorageKey = $"selfies/{session:N}/x.enc",
            ContentType = "image/jpeg", SizeBytes = 1, Sha256 = new string('A', 64), IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
        };
        var front = Page(session, "DOCUMENT_FRONT", DateTimeOffset.UtcNow.AddMinutes(-1));
        var c = new Case
        {
            Selfie = selfie, Front = front,
            Ocr = Result(CheckType.OCR, StationKey.DOCUMENT_VERIFICATION),
            Pad = Result(CheckType.LIVENESS, StationKey.BIOMETRIC_VERIFICATION),
            Face = Result(CheckType.FACE_MATCH, StationKey.BIOMETRIC_VERIFICATION),
            Live = new LivenessAttempt
            {
                Id = Guid.NewGuid(), KycSessionId = session, AttemptNumber = 1, ChallengeId = Guid.NewGuid(), ChallengeSequence = "LEFT",
                PolicyVersion = "p", Outcome = "LIVE_CONFIRMED", PadModelId = "test-pad", PadScore = 0.9, PadMinimum = 0.8, EvidenceId = selfie.Id,
                State = LivenessAttemptState.FINAL, SpokenSentence = "Two blue kites drift above the quiet market.",
            },
            Comparison = new FaceComparison
            {
                Id = Guid.NewGuid(), KycSessionId = session, DocumentKey = "DOCUMENT", DocumentType = "PAN", Outcome = "PASSED",
                ReasonCode = "AT_OR_ABOVE_THRESHOLD", Score = 0.8, Threshold = 0.5, ModelId = "test-face", PolicyVersion = "p",
                ContractVersion = "c", SelfieEvidenceId = selfie.Id, DocumentEvidenceId = front.Id, IsCurrent = true,
                CreatedAt = DateTimeOffset.UtcNow,
            },
        };
        db.AddRange(c.Selfie, c.Front, c.Ocr, c.Pad, c.Face, c.Live, c.Comparison);
        db.AddRange(
            Pass(session, AssessmentType.DOCUMENT_CLASSIFICATION, "DOCUMENT", "test-route", front.Id),
            Pass(session, AssessmentType.FACE_MATCH, "DOCUMENT", "test-face", selfie.Id));
        foreach (var (type, method) in AttemptBound)
        {
            var record = Pass(session, type, null, method, selfie.Id);
            record.AttemptId = c.Live.Id;
            db.Add(record);
        }
        return c;
    }

    private static readonly (AssessmentType Type, string Method)[] AttemptBound =
    [
        (AssessmentType.ACTIVE_LIVENESS, "test-challenge"), (AssessmentType.SPOKEN_RESPONSE, "test-speech"),
        (AssessmentType.PRESENTATION_ATTACK, "test-pad"), (AssessmentType.INJECTION_REPLAY, "test-injection"),
    ];

    private static AssessmentRecord Pass(Guid session, AssessmentType type, string? requirement, string method, Guid evidence) => new()
    {
        AssessmentId = Guid.NewGuid(), KycSessionId = session, Type = type, SubjectKey = AssessmentSubjects.Key(type, requirement),
        Revision = 1, RequirementKey = requirement, Mandatory = true, Outcome = CheckOutcome.PASSED, ReasonCode = "TEST_PASS",
        Explanation = "Synthetic pass.", EvidenceRefsJson = $"[\"{evidence}\"]", Source = AssessmentSource.PROCESSING_SERVICE,
        ProviderRefJson = "{\"provider\":\"test\",\"simulated\":false}", MethodId = method, RuleVersion = "r", PolicyVersion = "p",
        IdempotencyKey = Guid.NewGuid().ToString("N"), AssessedAt = DateTimeOffset.UtcNow,
    };

    private static CapturedEvidence Page(Guid session, string type, DateTimeOffset at, string? requirement = null) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = session, EvidenceType = Enum.Parse<EvidenceType>(type), RequirementKey = requirement,
        SideKey = requirement is null ? null : "FRONT", StorageKey = $"documents/{session:N}/{Guid.NewGuid():N}.enc",
        ContentType = "image/jpeg", SizeBytes = 1, Sha256 = new string('B', 64), IsCurrent = true, CapturedAt = at,
    };

    /// <summary>A recapture as the product leaves it: the old page stays, no longer current, and a new one takes its place.</summary>
    private static CapturedEvidence Replace(KycDbContext db, CapturedEvidence old)
    {
        old.IsCurrent = false;
        var page = Page(old.KycSessionId, old.EvidenceType.ToString(), DateTimeOffset.UtcNow.AddMinutes(1), old.RequirementKey);
        db.Add(page);
        return page;
    }

    [Theory]
    [InlineData("nothing replaced", false)]
    [InlineData("portrait page replaced", true)]
    [InlineData("page of a document that needs no portrait replaced", true)]
    public async Task A_comparison_counts_only_for_the_pages_each_document_holds_now(string what, bool blocked)
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            var session = c.Selfie.KycSessionId;
            (CapturedEvidence Page, SessionRequirementProgress Row) Document(string key)
            {
                var page = Page(session, "DOCUMENT_FRONT", DateTimeOffset.UtcNow.AddMinutes(-1), key);
                var row = new SessionRequirementProgress
                {
                    Id = Guid.NewGuid(), KycSessionId = session, RequirementKey = key, SideKey = "FRONT", ExpectedDocumentType = key,
                    CurrentEvidenceId = page.Id, Status = RequirementSideStatus.CAPTURED,
                };
                db.AddRange(page, row);
                return (page, row);
            }

            db.Remove(c.Front);
            var pan = Document("PAN");
            var other = Document("OTHER");
            c.Comparison.DocumentKey = "PAN";
            c.Comparison.DocumentEvidenceId = pan.Page.Id;
            db.Add(new FaceComparison
            {
                Id = Guid.NewGuid(), KycSessionId = session, DocumentKey = "OTHER", DocumentType = "OTHER", Outcome = "NOT_APPLICABLE",
                ReasonCode = "PORTRAIT_NOT_FOUND", PolicyVersion = "p", ContractVersion = "c", SelfieEvidenceId = c.Selfie.Id,
                IsCurrent = true, CreatedAt = DateTimeOffset.UtcNow,
            });
            if (what == "portrait page replaced") pan.Row.CurrentEvidenceId = Replace(db, pan.Page).Id;
            if (what.StartsWith("page of a document")) other.Row.CurrentEvidenceId = Replace(db, other.Page).Id;
        });
        Assert.Equal(blocked, blockers.Contains(AutomatedApprovalGate.NoFaceMatch));
    }

    private async Task<IReadOnlyList<string>> BlockersAsync(Action<KycDbContext, Case> change, ApprovedVerificationModels? approved = null)
    {
        var (state, _) = await factory.NewSessionAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var c = Complete(db, state.Id);
        change(db, c);
        return await new AutomatedApprovalGate(db, approved ?? TestOnly, ApprovedDocumentRoutes.None,
            scope.ServiceProvider.GetRequiredService<Kyc.API.Services.Validation.DocumentCalendar>()).BlockersAsync(state.Id, default);
    }

    /// <summary>What remains of an otherwise complete case: it has no document requirements and no route exists.</summary>
    private static readonly string[] RouteBlockers = [DocumentAssurance.NoApprovedRoute, DocumentAssurance.NoMandatoryDocuments];
    /// <summary>The recorded classification is a method of a document route, and no route is approved.</summary>
    private const string Unrouted = "ASSESSMENT_DOCUMENT_CLASSIFICATION_NOT_APPROVED";

    [Fact]
    public async Task A_complete_set_of_real_passes_from_approved_models_is_still_blocked_without_a_document_route() =>
        Assert.Equal([Unrouted, .. RouteBlockers], await BlockersAsync((_, _) => { }));

    [Fact]
    public async Task On_the_one_document_workflow_the_same_recorded_passes_are_still_blocked()
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var all = await (await admin.GetAsync("/api/workflows/definitions")).ReadAsync<List<Kyc.API.DTOs.WorkflowDefinitionDto>>();
        (await admin.PostAsync($"/api/workflows/definitions/{all.Single(d => d.Code == ApiHelpers.SeededDefault).Id}/default", null)).EnsureSuccessStatusCode();
        var blockers = await BlockersAsync((_, _) => { });
        Assert.NotEmpty(blockers);
        Assert.Contains(DocumentAssurance.NoApprovedRoute, blockers);
        Assert.Contains("MANDATORY_PAGE_MISSING", blockers); // nothing was captured, and a missing page is never a pass
    }

    [Fact]
    public async Task The_product_approves_no_model_so_even_complete_passes_are_blocked()
    {
        var blockers = await BlockersAsync((_, _) => { }, ApprovedVerificationModels.None);
        // The recorded passes come from methods nobody approved, so each says so.
        Assert.Equal(
        [
            Unrouted, "ASSESSMENT_ACTIVE_LIVENESS_NOT_APPROVED", "ASSESSMENT_SPOKEN_RESPONSE_NOT_APPROVED",
            "ASSESSMENT_PRESENTATION_ATTACK_NOT_APPROVED", "ASSESSMENT_INJECTION_REPLAY_NOT_APPROVED",
            "ASSESSMENT_FACE_MATCH_NOT_APPROVED", .. RouteBlockers, AutomatedApprovalGate.NoPad, AutomatedApprovalGate.NoFaceMatch,
        ], blockers);
        Assert.Same(ApprovedDocumentRoutes.None, factory.Services.GetRequiredService<ApprovedDocumentRoutes>());
        Assert.Empty(ApprovedDocumentRoutes.None.Ids);
        Assert.Same(ApprovedVerificationModels.None, factory.Services.GetRequiredService<ApprovedVerificationModels>());
    }

    // AD-3: the spoken response, on its own, against the gate the product registers. The pass it starts from exists only here.

    private static AssessmentRecord Spoken(KycDbContext db) =>
        db.AssessmentRecords.Local.Single(r => r.Type == AssessmentType.SPOKEN_RESPONSE);

    private static IEnumerable<string> SpokenBlockers(IEnumerable<string> blockers) =>
        blockers.Where(b => b.StartsWith("ASSESSMENT_SPOKEN_RESPONSE_"));

    [Theory]
    [InlineData("missing", "MISSING")]
    [InlineData("UNAVAILABLE", "UNAVAILABLE")]
    [InlineData("UNSUPPORTED", "UNSUPPORTED")]
    [InlineData("FAILED", "FAILED")]
    [InlineData("INCONCLUSIVE", "INCONCLUSIVE")]
    [InlineData("SIMULATED", "SIMULATED")]
    [InlineData("earlier attempt", "MISMATCHED")]
    [InlineData("no attempt", "MISMATCHED")]
    [InlineData("a newer attempt has finished", "MISMATCHED")]
    [InlineData("no sentence issued", "MISMATCHED")]
    [InlineData("earlier selfie", "STALE")]
    [InlineData("no evidence", "MISMATCHED")]
    [InlineData("method of another check", "NOT_APPROVED")]
    public async Task A_spoken_response_that_is_absent_unsound_or_of_another_attempt_blocks(string what, string expected)
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            var spoken = Spoken(db);
            switch (what)
            {
                case "missing": db.Remove(spoken); break;
                case "earlier attempt": spoken.AttemptId = Guid.NewGuid(); break;
                case "no attempt": spoken.AttemptId = null; break;
                case "a newer attempt has finished":
                    db.Add(new LivenessAttempt
                    {
                        Id = Guid.NewGuid(), KycSessionId = c.Live.KycSessionId, AttemptNumber = 2, ChallengeId = Guid.NewGuid(),
                        ChallengeSequence = "LEFT", PolicyVersion = "p", State = LivenessAttemptState.FINAL, EvidenceId = c.Selfie.Id,
                        SpokenSentence = "Nine red boats rest beside the busy river.",
                    });
                    break;
                case "no sentence issued": c.Live.SpokenSentence = null; break;
                case "earlier selfie": spoken.EvidenceRefsJson = $"[\"{Guid.NewGuid()}\"]"; break;
                case "no evidence": spoken.EvidenceRefsJson = "[]"; break;
                case "method of another check": spoken.MethodId = "test-face"; break;
                default: spoken.Outcome = Enum.Parse<CheckOutcome>(what); break;
            }
        });

        Assert.Equal([$"ASSESSMENT_SPOKEN_RESPONSE_{expected}"], SpokenBlockers(blockers));
    }

    [Fact]
    public async Task A_sound_spoken_response_satisfies_its_own_requirement_and_nothing_else()
    {
        Assert.Empty(SpokenBlockers(await BlockersAsync((_, _) => { })));

        var alone = await BlockersAsync((db, _) => db.RemoveRange(db.AssessmentRecords.Local
            .Where(r => r.Type != AssessmentType.SPOKEN_RESPONSE).ToList()));
        Assert.Empty(SpokenBlockers(alone));
        foreach (var other in new[] { "ACTIVE_LIVENESS", "PRESENTATION_ATTACK", "INJECTION_REPLAY", "FACE_MATCH" })
            Assert.Contains($"ASSESSMENT_{other}_MISSING", alone);
    }

    [Theory]
    [InlineData("simulated PAD", AutomatedApprovalGate.Simulated)]
    [InlineData("missing PAD", AutomatedApprovalGate.NoPad)]
    [InlineData("unapproved PAD", AutomatedApprovalGate.NoPad)]
    [InlineData("PAD below minimum", AutomatedApprovalGate.NoPad)]
    [InlineData("PAD of an earlier selfie", AutomatedApprovalGate.NoPad)]
    [InlineData("liveness inconclusive", AutomatedApprovalGate.NoPad)]
    [InlineData("simulated face match", AutomatedApprovalGate.Simulated)]
    [InlineData("missing face match", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("unapproved face model", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("face below threshold", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("face of an earlier selfie", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("face of a replaced document page", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("face that names no document image", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("a document without a comparison", AutomatedApprovalGate.NoFaceMatch)]
    [InlineData("a check with a warning", AutomatedApprovalGate.NotPassed)]
    [InlineData("a skipped check", AutomatedApprovalGate.NotPassed)]
    [InlineData("a failed check", AutomatedApprovalGate.NotPassed)]
    [InlineData("an inconclusive check", AutomatedApprovalGate.NotPassed)]
    [InlineData("no document reading", AutomatedApprovalGate.NoDocumentReading)]
    public async Task Any_missing_or_unsound_piece_blocks_approval(string what, string expected)
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            switch (what)
            {
                case "simulated PAD": c.Pad.IsMock = true; break;
                case "missing PAD": db.Remove(c.Live); break;
                case "unapproved PAD": c.Live.PadModelId = "someone-elses"; break;
                case "PAD below minimum": c.Live.PadScore = 0.5; break;
                case "PAD of an earlier selfie": c.Live.EvidenceId = Guid.NewGuid(); break;
                case "liveness inconclusive": c.Live.Outcome = "INCONCLUSIVE"; break;
                case "simulated face match": c.Face.IsMock = true; break;
                case "missing face match": db.Remove(c.Comparison); break;
                case "unapproved face model": c.Comparison.ModelId = "someone-elses"; break;
                case "face below threshold": c.Comparison.Score = 0.4; break;
                case "face of an earlier selfie": c.Comparison.SelfieEvidenceId = Guid.NewGuid(); break;
                case "face of a replaced document page": Replace(db, c.Front); break;
                case "face that names no document image": c.Comparison.DocumentEvidenceId = null; break;
                case "a document without a comparison":
                    db.Add(new SessionRequirementProgress
                    {
                        Id = Guid.NewGuid(), KycSessionId = c.Selfie.KycSessionId, RequirementKey = "PASSPORT", SideKey = "INFO_PAGE", ExpectedDocumentType = "PASSPORT",
                        CurrentEvidenceId = Guid.NewGuid(), Status = RequirementSideStatus.CAPTURED,
                    });
                    break;
                case "a check with a warning": c.Face.Status = CheckStatus.WARNING; break;
                case "no document reading": db.Remove(c.Ocr); break;
                case "a skipped check": c.Face.Status = CheckStatus.SKIPPED; break;
                case "a failed check": c.Face.Status = CheckStatus.FAILED; break;
                case "an inconclusive check": c.Face.Status = CheckStatus.INCONCLUSIVE; break;
            }
        });
        Assert.Contains(expected, blockers);
    }

    // Attempt lifecycle: a pass speaks only for the newest attempt, finished, on the selfie the case holds.

    private static readonly string[] SelfieBound =
        ["ACTIVE_LIVENESS", "SPOKEN_RESPONSE", "PRESENTATION_ATTACK", "INJECTION_REPLAY", "FACE_MATCH"];

    private static IEnumerable<string> Mismatched => SelfieBound.Select(t => $"ASSESSMENT_{t}_MISMATCHED");

    private static LivenessAttempt Attempt(KycDbContext db, Guid session, int number, LivenessAttemptState state, Guid? selfie = null)
    {
        var attempt = new LivenessAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = session, AttemptNumber = number, ChallengeId = Guid.NewGuid(), ChallengeSequence = "LEFT",
            PolicyVersion = "p", State = state, EvidenceId = selfie, SpokenSentence = "Nine red boats rest beside the busy river.",
        };
        db.Add(attempt);
        return attempt;
    }

    [Fact]
    public async Task The_current_finished_attempt_satisfies_its_own_requirements()
    {
        var blockers = await BlockersAsync((_, _) => { });
        Assert.DoesNotContain(blockers, b => SelfieBound.Any(t => b.StartsWith($"ASSESSMENT_{t}_")));
        Assert.DoesNotContain(AutomatedApprovalGate.NoPad, blockers);
        Assert.DoesNotContain(AutomatedApprovalGate.NoFaceMatch, blockers);
    }

    [Theory]
    [InlineData(LivenessAttemptState.ISSUED)]
    [InlineData(LivenessAttemptState.PROCESSING)]
    [InlineData(LivenessAttemptState.EXPIRED)]
    [InlineData(LivenessAttemptState.FINAL)] // finished without keeping a selfie: a retry
    public async Task A_newer_attempt_ends_the_earlier_one_before_it_produces_anything(LivenessAttemptState state)
    {
        var blockers = await BlockersAsync((db, c) => Attempt(db, c.Live.KycSessionId, 2, state));
        Assert.All(Mismatched, b => Assert.Contains(b, blockers));
        Assert.Contains(AutomatedApprovalGate.NoPad, blockers);
    }

    [Fact]
    public async Task A_result_arriving_late_for_a_superseded_attempt_stays_ineligible()
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            Attempt(db, c.Live.KycSessionId, 2, LivenessAttemptState.ISSUED);
            // The older attempt finishes, and records its passes, after the newer one began.
            c.Live.CompletedAt = DateTimeOffset.UtcNow.AddMinutes(1);
            foreach (var (type, method) in AttemptBound)
            {
                var late = Pass(c.Live.KycSessionId, type, null, method, c.Selfie.Id);
                (late.AttemptId, late.Revision, late.AssessedAt) = (c.Live.Id, 2, DateTimeOffset.UtcNow.AddMinutes(1));
                db.Add(late);
            }
        });
        Assert.All(Mismatched, b => Assert.Contains(b, blockers));
    }

    [Fact]
    public async Task Repeated_retries_bring_no_earlier_attempt_back()
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            Attempt(db, c.Live.KycSessionId, 2, LivenessAttemptState.FINAL, c.Selfie.Id);
            Attempt(db, c.Live.KycSessionId, 3, LivenessAttemptState.EXPIRED);
            Attempt(db, c.Live.KycSessionId, 4, LivenessAttemptState.ISSUED);
        });
        Assert.All(Mismatched, b => Assert.Contains(b, blockers));
    }

    [Theory]
    [InlineData("ACTIVE_LIVENESS")]
    [InlineData("SPOKEN_RESPONSE")]
    [InlineData("PRESENTATION_ATTACK")]
    [InlineData("INJECTION_REPLAY")]
    public async Task A_pass_of_another_or_no_attempt_does_not_combine_with_the_current_one(string type)
    {
        foreach (var other in new Guid?[] { Guid.NewGuid(), null })
        {
            var blockers = await BlockersAsync((db, _) =>
                db.AssessmentRecords.Local.Single(r => r.Type.ToString() == type).AttemptId = other);
            Assert.Contains($"ASSESSMENT_{type}_MISMATCHED", blockers);
        }
    }

    [Fact]
    public async Task A_replaced_selfie_ends_every_assessment_made_on_it()
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            c.Selfie.IsCurrent = false;
            var replacement = new CapturedEvidence
            {
                Id = Guid.NewGuid(), KycSessionId = c.Selfie.KycSessionId, EvidenceType = EvidenceType.SELFIE, StorageKey = "selfies/y.enc",
                ContentType = "image/jpeg", SizeBytes = 1, Sha256 = new string('C', 64), IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow.AddMinutes(1),
            };
            db.Add(replacement);
            Attempt(db, c.Live.KycSessionId, 2, LivenessAttemptState.FINAL, replacement.Id);
        });
        Assert.All(SelfieBound, t => Assert.Contains($"ASSESSMENT_{t}_STALE", blockers));
        Assert.Contains(AutomatedApprovalGate.NoPad, blockers);
        Assert.Contains(AutomatedApprovalGate.NoFaceMatch, blockers);
    }

    [Fact]
    public async Task A_pass_that_names_no_evidence_is_not_a_pass()
    {
        var blockers = await BlockersAsync((db, _) =>
        {
            foreach (var record in db.AssessmentRecords.Local) record.EvidenceRefsJson = "[]";
        });
        Assert.All(SelfieBound.Append("DOCUMENT_CLASSIFICATION"), t => Assert.Contains($"ASSESSMENT_{t}_MISMATCHED", blockers));
    }

    [Fact]
    public async Task A_journey_on_simulated_checks_goes_to_a_person_and_destroys_nothing_even_with_the_mock_face_match_allowed()
    {
        // The factory has Biometrics:AllowMockFaceMatch=true and every simulated check passes: before the gate this was a pass.
        var (state, client, _) = await factory.ManualReviewAfterSimulatedPassAsync();
        Assert.Equal((SessionStatus.MANUAL_REVIEW, VerificationOutcome.MANUAL_REVIEW), (state.Status, state.Outcome));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.False(db.CasePurges.Any(p => p.KycSessionId == state.Id));
        Assert.All(db.CapturedEvidence.Where(e => e.KycSessionId == state.Id).ToList(), e => Assert.Null(e.DeletedAt));
        Assert.True(Directory.EnumerateFiles(factory.StoragePath, "*.enc", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task A_recorded_pass_that_is_not_valid_destroys_nothing()
    {
        var (state, _, _) = await factory.ManualReviewAfterSimulatedPassAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        // As a faulty or tampered code path would leave it: a "passed" outcome over simulated checks.
        var session = db.KycSessions.Single(s => s.Id == state.Id);
        session.Outcome = VerificationOutcome.DEMO_PASSED;
        session.Status = SessionStatus.COMPLETED;
        await db.SaveChangesAsync();

        await scope.ServiceProvider.GetRequiredService<CasePurgeService>().ExecuteAsync(state.Id, SystemActors.Retention, default);

        db.ChangeTracker.Clear();
        var purge = db.CasePurges.Single(p => p.KycSessionId == state.Id);
        Assert.Equal((CasePurgeStatus.INCOMPLETE, "APPROVAL_NOT_VALID", 0), (purge.Status, purge.LastFailure, purge.ImagesDeleted));
        Assert.All(db.CapturedEvidence.Where(e => e.KycSessionId == state.Id).ToList(), e => Assert.Null(e.DeletedAt));
    }
}
