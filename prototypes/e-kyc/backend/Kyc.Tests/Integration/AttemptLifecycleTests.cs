using System.Net;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services.Assessments;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Validation;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kyc.Tests.Integration;

/// <summary>
/// Document evidence against the product's gate on a requirement session: authenticity, issuer, classification and the reading
/// speak only for the page the case holds now. The route approved here exists only in this test.
/// </summary>
public sealed class DocumentEvidenceFreshnessTests(KycApiFactory factory) : IClassFixture<KycApiFactory>
{
    private static readonly AssuranceRoute Pan = AssuranceRoutes.For(DocumentKind.PAN);
    private static readonly ApprovedDocumentRoutes TestRoute = new(new HashSet<string> { Pan.RouteId, Pan.ApprovalId });

    private sealed record Built(Guid Session, CapturedEvidence Page, SessionRequirementProgress Row, DocumentOcrResult Reading,
        List<AssessmentRecord> Records);

    private static CapturedEvidence Page(Guid session, string key, string side) => new()
    {
        Id = Guid.NewGuid(), KycSessionId = session, EvidenceType = EvidenceType.DOCUMENT_FRONT, RequirementKey = key, SideKey = side,
        StorageKey = $"documents/{session:N}/{Guid.NewGuid():N}.enc", ContentType = "image/jpeg", SizeBytes = 1,
        Sha256 = new string('B', 64), IsCurrent = true, CapturedAt = DateTimeOffset.UtcNow,
    };

    private async Task<IReadOnlyList<string>> BlockersAsync(Action<KycDbContext, Built> change)
    {
        var (state, _) = await factory.NewSessionAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var facts = (await CaseFacts.LoadAsync(db, state.Id, default))!;
        // The one-document workflow offers three alternatives; the applicant here supplies the PAN card.
        var requirement = facts.Snapshot.Requirements!.Single(r => r.DocumentType == RequiredDocumentType.PAN);
        var side = requirement.Sides.OrderBy(s => s.Sequence).First().SideKey;

        var page = Page(state.Id, requirement.Key, side);
        var row = await db.SessionRequirementProgress.SingleOrDefaultAsync(p =>
            p.KycSessionId == state.Id && p.RequirementKey == requirement.Key && p.SideKey == side);
        if (row is null)
        {
            row = new SessionRequirementProgress
            {
                Id = Guid.NewGuid(), KycSessionId = state.Id, RequirementKey = requirement.Key, SideKey = side, ExpectedDocumentType = "PAN",
            };
            db.Add(row);
        }
        (row.CurrentEvidenceId, row.Status) = (page.Id, RequirementSideStatus.CAPTURED);
        var reading = new DocumentOcrResult
        {
            Id = Guid.NewGuid(), KycSessionId = state.Id, Attempt = 1, FrontEvidenceId = page.Id, RequirementKey = requirement.Key,
            DocumentType = "PAN", RecommendedAction = "PROCEED", Engine = "test", EngineVersion = "1", SchemaVersion = "1",
            CatalogueVersion = "1", MaskingPolicyVersion = "1", IsCurrent = true, CreatedAt = DateTimeOffset.UtcNow,
        };
        var records = Pan.Pages[PageKey.FRONT].Where(l => l.Applies && l.Mandatory)
            .Select(l => AssessmentSubjects.PageLayers[l.Layer]).Append(AssessmentType.DOCUMENT_CLASSIFICATION)
            .Select(type =>
            {
                var pageKey = type == AssessmentType.DOCUMENT_CLASSIFICATION ? (PageKey?)null : PageKey.FRONT;
                return new AssessmentRecord
                {
                    AssessmentId = Guid.NewGuid(), KycSessionId = state.Id, Type = type,
                    SubjectKey = AssessmentSubjects.Key(type, requirement.Key, pageKey), Revision = 1, RequirementKey = requirement.Key,
                    DocumentKind = DocumentKind.PAN, PageKey = pageKey, Mandatory = true, Outcome = CheckOutcome.PASSED,
                    ReasonCode = "TEST_PASS", Explanation = "Synthetic pass.", EvidenceRefsJson = $"[\"{page.Id}\"]",
                    Source = AssessmentSource.PROCESSING_SERVICE, ProviderRefJson = "{\"provider\":\"test\",\"simulated\":false}",
                    MethodId = Pan.ApprovalId, RuleVersion = "r", PolicyVersion = "p", IdempotencyKey = Guid.NewGuid().ToString("N"),
                    AssessedAt = DateTimeOffset.UtcNow,
                };
            }).ToList();
        db.AddRange(page, reading);
        db.AddRange(records);
        db.Add(new VerificationResult
        {
            Id = Guid.NewGuid(), KycSessionId = state.Id, Station = StationKey.DOCUMENT_VERIFICATION, CheckType = CheckType.OCR,
            Status = CheckStatus.PASSED, IsMock = false, IsCurrent = true, CreatedAt = DateTimeOffset.UtcNow,
        });

        change(db, new(state.Id, page, row, reading, records));
        return await new AutomatedApprovalGate(db, ApprovedVerificationModels.None, TestRoute,
            scope.ServiceProvider.GetRequiredService<DocumentCalendar>()).BlockersAsync(state.Id, default);
    }

    /// <summary>The blockers that say a document was not established. Field-level detail findings are not the subject here.</summary>
    private static List<string> Document(IEnumerable<string> blockers) => blockers.Where(b =>
        b.StartsWith("DOCUMENT_") || b.StartsWith("ASSESSMENT_DOCUMENT_") || b == AutomatedApprovalGate.PageMissing).ToList();

    [Fact]
    public async Task Current_passes_on_the_current_page_satisfy_the_document_requirements() =>
        Assert.Empty(Document(await BlockersAsync((_, _) => { })));

    [Fact]
    public async Task A_replaced_document_ends_authenticity_issuer_classification_and_reading()
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            c.Page.IsCurrent = false;
            var replacement = Page(c.Session, c.Row.RequirementKey, c.Row.SideKey);
            db.Add(replacement);
            c.Row.CurrentEvidenceId = replacement.Id;
        });
        Assert.Contains(DocumentAssurance.AssessmentMissing, blockers);
        Assert.Contains("ASSESSMENT_DOCUMENT_CLASSIFICATION_STALE", blockers);
        Assert.Contains(AutomatedApprovalGate.NoDocumentReading, blockers);
    }

    [Fact]
    public async Task A_reading_that_stopped_being_current_is_not_used_although_its_page_is_still_held()
    {
        var blockers = await BlockersAsync((_, c) => c.Reading.IsCurrent = false);
        Assert.Contains(AutomatedApprovalGate.NoDocumentReading, blockers);
    }

    [Theory]
    [InlineData("no evidence")]
    [InlineData("another held image")]
    public async Task A_page_pass_that_does_not_rest_on_that_page_counts_for_nothing(string what)
    {
        var blockers = await BlockersAsync((db, c) =>
        {
            var other = Page(c.Session, "SOMETHING_ELSE", "FRONT");
            db.Add(other);
            foreach (var record in c.Records.Where(r => r.PageKey != null))
                record.EvidenceRefsJson = what == "no evidence" ? "[]" : $"[\"{other.Id}\"]";
        });
        Assert.Contains(DocumentAssurance.AssessmentMissing, blockers);
    }
}

/// <summary>
/// The three ways a person can approve, once a newer attempt has begun. The case passes its attempt-bound checks first, under
/// models approved only in this host, so that the refusal can only be about freshness.
/// </summary>
public sealed class SupersededAttemptReviewTests(ApprovedTestModelsFactory factory) : IClassFixture<ApprovedTestModelsFactory>
{
    private static readonly string[] Superseded =
    [
        "ASSESSMENT_ACTIVE_LIVENESS_MISMATCHED", "ASSESSMENT_PRESENTATION_ATTACK_MISMATCHED",
        "ASSESSMENT_INJECTION_REPLAY_MISMATCHED", "ASSESSMENT_SPOKEN_RESPONSE_MISMATCHED",
    ];

    private async Task<(Guid Id, HttpClient Admin)> PassingAttemptInReviewAsync()
    {
        factory.Permissive = false;
        await factory.ApproverAsync();
        var (state, _) = await factory.ManualReviewSessionAsync();
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var selfie = await db.CapturedEvidence.SingleAsync(e => e.KycSessionId == state.Id && e.IsCurrent && e.EvidenceType == EvidenceType.SELFIE);
        var attempt = new LivenessAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = state.Id, AttemptNumber = 1, ChallengeId = Guid.NewGuid(), ChallengeSequence = "LEFT",
            PolicyVersion = "p", State = LivenessAttemptState.FINAL, EvidenceId = selfie.Id, SpokenSentence = "Two blue kites drift above.",
        };
        db.Add(attempt);
        var latest = await AssessmentOrchestrator.LatestAsync(db, state.Id, default);
        foreach (var (type, method) in new[]
            {
                (AssessmentType.ACTIVE_LIVENESS, "test-challenge"), (AssessmentType.PRESENTATION_ATTACK, "test-pad"),
                (AssessmentType.INJECTION_REPLAY, "test-injection"), (AssessmentType.SPOKEN_RESPONSE, "test-speech"),
            })
        {
            var subject = AssessmentSubjects.Key(type);
            db.Add(new AssessmentRecord
            {
                AssessmentId = Guid.NewGuid(), KycSessionId = state.Id, Type = type, SubjectKey = subject,
                Revision = latest.TryGetValue(subject, out var previous) ? previous.Revision + 1 : 1, AttemptId = attempt.Id, Mandatory = true,
                Outcome = CheckOutcome.PASSED, ReasonCode = "TEST_PASS", Explanation = "Synthetic pass.",
                EvidenceRefsJson = $"[\"{selfie.Id}\"]", Source = AssessmentSource.PROCESSING_SERVICE,
                ProviderRefJson = "{\"provider\":\"test\",\"simulated\":false}", MethodId = method, RuleVersion = "r", PolicyVersion = "p",
                IdempotencyKey = Guid.NewGuid().ToString("N"), AssessedAt = DateTimeOffset.UtcNow,
            });
        }
        await db.SaveChangesAsync();

        var blockers = await admin.BlockerIdsAsync(state.Id);
        Assert.DoesNotContain(blockers, b => Superseded.Any(s => b.Contains(s[..s.LastIndexOf('_')])));
        return (state.Id, admin);
    }

    private async Task BeginNewerAttemptAsync(Guid session)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        db.Add(new LivenessAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = session, AttemptNumber = 2, ChallengeId = Guid.NewGuid(), ChallengeSequence = "LEFT",
            PolicyVersion = "p", State = LivenessAttemptState.ISSUED, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<(long, string)>> HistoryAsync(Guid session)
    {
        using var scope = factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<KycDbContext>().AssessmentRecords.AsNoTracking()
                .Where(r => r.KycSessionId == session).OrderBy(r => r.Id).ToListAsync())
            .Select(r => (r.Id, $"{r.SubjectKey}|{r.Revision}|{r.Outcome}|{r.AttemptId}|{r.EvidenceRefsJson}")).ToList();
    }

    private static async Task RefusedAsync(HttpResponseMessage response, params string[] expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}");
        Assert.All(expected, code => Assert.Contains(code, body));
    }

    [Fact]
    public async Task Neither_a_direct_approval_nor_an_exception_request_uses_the_earlier_attempt()
    {
        var (id, admin) = await PassingAttemptInReviewAsync();
        await BeginNewerAttemptAsync(id);
        var history = await HistoryAsync(id);

        var blockers = await admin.BlockerIdsAsync(id);
        Assert.All(Superseded, s => Assert.Contains(s, blockers));
        await RefusedAsync(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: await factory.CurrentEvidenceAsync(id)), "EXCEPTION_REQUIRED");
        await RefusedAsync(await factory.RequestExceptionAsync(admin, id), ["NON_WAIVABLE_CONTROL", .. Superseded]);
        Assert.Equal(history, await HistoryAsync(id));
    }

    // The request is refused as stale under the product's policy, and even under one that would permit every blocker.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pending_request_is_not_approvable_once_its_attempt_is_superseded(bool permissive)
    {
        var (id, admin) = await PassingAttemptInReviewAsync();
        factory.Permissive = true;
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        factory.Permissive = permissive;
        await BeginNewerAttemptAsync(id);
        var history = await HistoryAsync(id);

        var approver = await factory.ApproverAsync();
        await RefusedAsync(await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION,
            evidence: await factory.CurrentEvidenceAsync(id)), "EXCEPTION_CHECKS_CHANGED");

        Assert.Equal(history, await HistoryAsync(id));
        using var scope = factory.Services.CreateScope();
        var session = await scope.ServiceProvider.GetRequiredService<KycDbContext>().KycSessions.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal((ReviewStatus.PENDING, VerificationOutcome.MANUAL_REVIEW), (session.ReviewStatus, session.Outcome));
    }
}

/// <summary>The product's gate and AD-11 policy, with biometric methods approved inside this test host only.</summary>
public sealed class ApprovedTestModelsFactory : KycApiFactory
{
    public bool Permissive { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new ApprovedVerificationModels(
                new HashSet<string> { "test-pad" }, new HashSet<string> { "test-face" })
            {
                Liveness = new HashSet<string> { "test-challenge" }, Injection = new HashSet<string> { "test-injection" },
                SpokenResponse = new HashSet<string> { "test-speech" },
            }));
            s.Replace(ServiceDescriptor.Singleton<IExceptionEligibility>(new Policy(this)));
        });
    }

    private sealed class Policy(ApprovedTestModelsFactory factory) : IExceptionEligibility
    {
        public bool Permits(DetailFinding? finding) => factory.Permissive || new ExceptionEligibility().Permits(finding);
    }
}
