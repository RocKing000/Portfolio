using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>Shared helpers: synthetic cases on the throw-away database and temporary storage of one test host.</summary>
public abstract class Ws9CaseTests
{
    protected readonly PurgeApiFactory factory;

    protected Ws9CaseTests(PurgeApiFactory factory)
    {
        this.factory = factory;
        factory.Faults.FailDeletesContaining = null;
        factory.Processing.Outcome = "SUCCESS";
        factory.Processing.AnalyzeDocumentType = "PAN";
        factory.Processing.AnalyzeAction = "PROCEED";
    }

    protected async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    protected async Task<(Guid Id, HttpClient Applicant)> PendingReviewAsync()
    {
        factory.Processing.AnalyzeAction = "MANUAL_REVIEW";
        ApiHelpers.Use("PASSPORT_ID");
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).EnsureSuccessStatusCode();
        (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).EnsureSuccessStatusCode();
        return (state.Id, client);
    }

    protected Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);

    protected int FileCount(Guid id) => new[] { "documents", "selfies" }
        .Select(f => Path.Combine(factory.StoragePath, f, id.ToString("N")))
        .Where(Directory.Exists).Sum(d => Directory.GetFiles(d, "*", SearchOption.AllDirectories).Length);

    protected Task<int> AuditAsync(string action, Guid id) =>
        WithDb(db => db.AdminAuditLogs.CountAsync(a => a.Action == action && a.EntityId == id.ToString()));

    /// <summary>As if the case had been opened before the historical cut-off.</summary>
    protected Task<int> MakeHistoricalAsync(Guid id) => WithDb(db => db.KycSessions.Where(s => s.Id == id)
        .ExecuteUpdateAsync(u => u.SetProperty(s => s.CreatedAt, EvidencePreservation.HistoricalCutoff.AddSeconds(-1))));
}

/// <summary>Decision D1: what a final decision leaves behind.</summary>
public sealed class Ws9MinimisationTests(PurgeApiFactory factory) : Ws9CaseTests(factory), IClassFixture<PurgeApiFactory>
{
    private const string Hash = "AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12AB12";
    private static readonly string[] Personal = ["SAMPLE PERSON", "1990-08-14", "DEMO STREET", "ABCPD1234E", "234E", Hash, "203.0.113.7"];

    /// <summary>One row in every other table that can hold a hash, a measurement or a provider's reading of the person.</summary>
    private Task<int> SeedEverywhereAsync(Guid id) => WithDb(async db =>
    {
        var now = DateTimeOffset.UtcNow;
        var selfie = await db.CapturedEvidence.FirstAsync(e => e.KycSessionId == id && e.EvidenceType == EvidenceType.SELFIE);
        db.DocumentPortraits.Add(new DocumentPortrait
        {
            Id = Guid.NewGuid(), KycSessionId = id, DocumentKey = "DOCUMENT", DocumentType = "PAN", SourceKey = Hash,
            PortraitEvidenceSha256 = Hash, Status = "FOUND", CreatedAt = now,
        });
        db.FaceComparisons.Add(new FaceComparison
        {
            Id = Guid.NewGuid(), KycSessionId = id, DocumentKey = "DOCUMENT", DocumentType = "PAN", SelfieEvidenceId = selfie.Id,
            DocumentEvidenceSha256 = Hash, SelfieEvidenceSha256 = Hash, IdempotencyKey = Guid.NewGuid().ToString("N"), Outcome = "INCONCLUSIVE",
            ReasonCode = "WS9_REASON", PolicyVersion = "p-1", ContractVersion = "c-1", CreatedAt = now,
        });
        db.FaceMatchAttempts.Add(new FaceMatchAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = id, PassportEvidenceSha256 = Hash, SelfieEvidenceSha256 = Hash,
            IdempotencyKey = Guid.NewGuid().ToString("N"), Outcome = "UNAVAILABLE", PolicyVersion = "p-1", ContractVersion = "c-1", CreatedAt = now,
        });
        db.ImageQualityComparisons.Add(new ImageQualityComparison
        {
            Id = Guid.NewGuid(), KycSessionId = id, EvidenceId = selfie.Id, EvidenceSha256 = Hash, ImplementationVersion = "i", ConfigVersion = "c",
            BaselineJson = $$"""{"schemaVersion":1,"documentDetected":true,"issues":[],"evidenceSha256":"{{Hash}}","implementationVersion":"i","configVersion":"c"}""",
            ShadowEvidenceSha256 = Hash, BaselineStartedAt = now, BaselineCompletedAt = now, CreatedAt = now,
        });
        db.LivenessAttempts.Add(new LivenessAttempt
        {
            Id = Guid.NewGuid(), KycSessionId = id, AttemptNumber = 1, ChallengeId = Guid.NewGuid(), ChallengeSequence = "BLINK",
            State = LivenessAttemptState.FINAL, IssuedAt = now, ExpiresAt = now, CompletedAt = now, EvidenceId = selfie.Id, PolicyVersion = "p-1",
            Outcome = "INCONCLUSIVE", ConfidenceJson = """{"frames":4}""", ProgressJson = $$"""{"lastHash":"{{Hash}}","openSamples":[0.31]}""",
        });
        db.VerificationResults.Add(new VerificationResult
        {
            Id = Guid.NewGuid(), KycSessionId = id, Station = StationKey.DOCUMENT_VERIFICATION, CheckType = CheckType.MRZ,
            Status = CheckStatus.INCONCLUSIVE, IsCurrent = false, CreatedAt = now,
            ResultJson = """{"status":"SUCCESS","provider":"ws9","lines":["SAMPLE PERSON"],"fields":{"dob":"1990-08-14"},"extractedData":{"documentNumber":"ABCPD1234E"},"payload":{"address":"12 DEMO STREET"}}""",
        });
        await db.KycSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ClientIp, "203.0.113.7"));
        return await db.SaveChangesAsync();
    });

    /// <summary>Every row of the case, as text.</summary>
    private Task<string> DumpAsync(Guid id) => WithDb(async db =>
    {
        var results = db.DocumentOcrResults.AsNoTracking().Where(r => r.KycSessionId == id).Select(r => r.Id);
        var rows = new List<object>();
        rows.AddRange(await db.KycSessions.AsNoTracking().Where(x => x.Id == id).ToListAsync());
        rows.AddRange(await db.KycSessionEvents.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.CapturedEvidence.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.VerificationResults.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.DocumentOcrResults.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.DocumentOcrFields.AsNoTracking().Where(x => results.Contains(x.DocumentOcrResultId)).ToListAsync());
        rows.AddRange(await db.DocumentPortraits.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.FaceComparisons.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.FaceMatchAttempts.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.ImageQualityComparisons.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.LivenessAttempts.AsNoTracking().Where(x => x.KycSessionId == id).ToListAsync());
        rows.AddRange(await db.AdminAuditLogs.AsNoTracking().Where(x => x.EntityId == id.ToString()).ToListAsync());
        var options = new JsonSerializerOptions { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles };
        return string.Join('\n', rows.Select(r => JsonSerializer.Serialize(r, r.GetType(), options)));
    });

    private async Task DecideAsync(Guid id) =>
        (await (await Admin()).RejectAsync(id, "Synthetic decision rationale recorded for this test case")).EnsureSuccessStatusCode();

    private Task<CasePurge> PurgeAsync(Guid id) => WithDb(db => db.CasePurges.AsNoTracking().SingleAsync(p => p.KycSessionId == id));

    [Fact]
    public async Task A_final_decision_removes_every_copy_of_personal_data_and_keeps_the_decision_record()
    {
        var (id, _) = await PendingReviewAsync();
        await SeedEverywhereAsync(id);
        var before = await DumpAsync(id);
        Assert.All(Personal, p => Assert.Contains(p, before));
        var checks = await WithDb(db => db.VerificationResults.CountAsync(r => r.KycSessionId == id));

        await DecideAsync(id);

        var after = await DumpAsync(id);
        Assert.All(Personal, p => Assert.DoesNotContain(p, after));
        Assert.False(await WithDb(db => db.DocumentOcrTexts.AnyAsync(t => t.KycSessionId == id)));
        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id)).Status);
        Assert.Equal(1, await AuditAsync("PERSONAL_DATA_MINIMISED", id));

        // The structured decision stays: outcomes, reasons, versions, actors and references.
        Assert.Equal(checks, await WithDb(db => db.VerificationResults.CountAsync(r => r.KycSessionId == id)));
        var review = await WithDb(db => db.ReviewRecords.AsNoTracking().SingleAsync(r => r.KycSessionId == id));
        Assert.Equal(("Synthetic decision rationale recorded for this test case", "admin", VerificationOutcome.REVIEW_REJECTED), (review.Comment, review.ReviewerName, review.OutcomeAfter));
        var reading = await WithDb(db => db.DocumentOcrResults.AsNoTracking().Include(r => r.Fields).SingleAsync(r => r.KycSessionId == id));
        Assert.Equal(("PASSPORT", "MANUAL_REVIEW"), (reading.DocumentType, reading.RecommendedAction));
        Assert.NotEmpty(reading.EngineVersion);
        Assert.NotEmpty(reading.Fields);
        // Only the check-digit status of a passport is kept, as a bare code (CaseMinimisation.CodeFields); every other value is gone.
        Assert.All(reading.Fields, f => { Assert.True(f.DisplayValue is null || (f.FieldName == "mrzStatus" && f.DisplayValue == "CHECK_DIGITS_VALID")); Assert.NotEmpty(f.ValidationStatus); });
        var comparison = await WithDb(db => db.FaceComparisons.AsNoTracking().SingleAsync(c => c.KycSessionId == id && c.ReasonCode == "WS9_REASON"));
        Assert.Equal(("INCONCLUSIVE", "p-1"), (comparison.Outcome, comparison.PolicyVersion));
        Assert.NotNull(comparison.SelfieEvidenceId);
        var mrz = await WithDb(db => db.VerificationResults.AsNoTracking().SingleAsync(r => r.KycSessionId == id && r.CheckType == CheckType.MRZ && !r.IsCurrent));
        Assert.Equal("""{"status":"SUCCESS","provider":"ws9"}""", mrz.ResultJson);

        // The staff view still opens.
        var detail = await (await (await Admin()).GetAsync($"/api/admin/sessions/{id}")).ReadAsync<AdminSessionDetailDto>();
        Assert.Equal("PURGED", detail.RawImages!.State);
    }

    [Fact]
    public async Task A_case_waiting_for_a_decision_keeps_its_data()
    {
        var (id, _) = await PendingReviewAsync();
        await SeedEverywhereAsync(id);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CasePurgeService>().RunDueAsync(default);
        var dump = await DumpAsync(id);
        Assert.Contains("SAMPLE PERSON", dump);
        Assert.Contains(Hash, dump);
    }

    /// <summary>A record left by an outcome that does not (or no longer) count as final, written past the usual trigger.</summary>
    private Task<int> SeedPurgeAsync(Guid id, VerificationOutcome outcome, CasePurgeStatus status = CasePurgeStatus.PENDING) => WithDb(async db =>
    {
        await db.KycSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Outcome, outcome));
        var now = DateTimeOffset.UtcNow;
        db.CasePurges.Add(new CasePurge
        {
            Id = Guid.NewGuid(), KycSessionId = id, Trigger = VerificationOutcome.DEMO_FAILED, Status = status, RequiredAt = now,
            NextAttemptAt = now.AddSeconds(-1),
        });
        return await db.SaveChangesAsync();
    });

    private async Task RunPurgesAsync()
    {
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<CasePurgeService>().RunDueAsync(default);
    }

    // DEMO_FAILED is final here today and stops being final with the WS1 change: the expectation follows IsFinal, so it holds on both.
    [Theory]
    [InlineData(VerificationOutcome.MANUAL_REVIEW)]
    [InlineData(VerificationOutcome.PENDING)]
    [InlineData(VerificationOutcome.DEMO_FAILED)]
    public async Task A_purge_record_is_carried_out_only_while_the_outcome_is_a_final_decision(VerificationOutcome outcome)
    {
        var (id, _) = await PendingReviewAsync();
        await SeedPurgeAsync(id, outcome);

        await RunPurgesAsync();

        if (FinalDecision.IsFinal(outcome))
        {
            Assert.Equal(0, FileCount(id));
            return;
        }
        Assert.Equal(3, FileCount(id));
        Assert.Contains("SAMPLE PERSON", await DumpAsync(id));
        Assert.True(await WithDb(db => db.RestrictedIdentifiers.AnyAsync(x => x.KycSessionId == id)));
        Assert.False(await WithDb(db => db.CasePurges.AnyAsync(p => p.KycSessionId == id)));
        Assert.Equal(1, await AuditAsync("PURGE_WITHDRAWN", id));

        if (outcome != VerificationOutcome.MANUAL_REVIEW) return;
        await DecideAsync(id); // the real decision gets its own record and is carried out
        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id)).Status);
        Assert.Equal(0, FileCount(id));
    }

    [Fact]
    public async Task A_completed_record_of_a_case_without_a_final_decision_is_kept_and_not_swept_again()
    {
        var (id, _) = await PendingReviewAsync();
        await SeedPurgeAsync(id, VerificationOutcome.MANUAL_REVIEW, CasePurgeStatus.COMPLETED);

        await RunPurgesAsync();

        Assert.Equal(3, FileCount(id));
        var row = await PurgeAsync(id);
        Assert.Equal((CasePurgeStatus.COMPLETED, (DateTimeOffset?)null), (row.Status, row.NextAttemptAt));
    }

    [Fact]
    public async Task A_case_from_before_the_cut_off_keeps_the_newly_covered_data()
    {
        var (id, _) = await PendingReviewAsync();
        await SeedEverywhereAsync(id);
        await MakeHistoricalAsync(id);

        await DecideAsync(id);

        var after = await DumpAsync(id);
        foreach (var kept in new[] { "SAMPLE PERSON", "1990-08-14", Hash, "203.0.113.7" }) Assert.Contains(kept, after);
        Assert.True(await WithDb(db => db.DocumentOcrTexts.AnyAsync(t => t.KycSessionId == id)));
        Assert.Equal(0, await AuditAsync("PERSONAL_DATA_MINIMISED", id));
    }

    [Fact]
    public async Task A_failed_minimisation_is_reported_incomplete_and_succeeds_on_retry()
    {
        var (id, _) = await PendingReviewAsync();
        var trigger = $"TR_FailMinimise_{id:N}";
#pragma warning disable EF1002 // identifiers built from a Guid inside a test database
        await WithDb(db => db.Database.ExecuteSqlRawAsync(
            $"CREATE TRIGGER {trigger} ON DocumentOcrFields AFTER UPDATE AS IF EXISTS (SELECT 1 FROM inserted i JOIN DocumentOcrResults r ON r.Id = i.DocumentOcrResultId WHERE r.KycSessionId = '{id}') THROW 50000, 'injected', 1;"));
        try
        {
            await DecideAsync(id);
            var purge = await PurgeAsync(id);
            Assert.Equal(CasePurgeStatus.INCOMPLETE, purge.Status);
            Assert.Contains("MINIMISATION_FAILED", purge.LastFailure);
            Assert.Contains("PERSONAL_DATA_REMAINS", purge.LastFailure);
            Assert.Equal(0, FileCount(id)); // the images did not wait
            Assert.Equal(0, await AuditAsync("PURGE_COMPLETED", id));
        }
        finally { await WithDb(db => db.Database.ExecuteSqlRawAsync($"DROP TRIGGER {trigger};")); }
#pragma warning restore EF1002

        await WithDb(db => db.CasePurges.Where(p => p.KycSessionId == id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.NextAttemptAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CasePurgeService>().RunDueAsync(default);
        Assert.Equal(CasePurgeStatus.COMPLETED, (await PurgeAsync(id)).Status);
        Assert.DoesNotContain("SAMPLE PERSON", await DumpAsync(id));
    }
}

/// <summary>Decision D2: originals of a pending case, 30 days after the last applicant or reviewer activity. Time is a test clock.</summary>
public sealed class Ws9PendingRetentionTests(PurgeApiFactory factory) : Ws9CaseTests(factory), IClassFixture<PurgeApiFactory>
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow;
    private static DateTimeOffset Day(double days) => Start.AddDays(days);

    private PendingOriginalsService Service(DateTimeOffset at, RetentionOptions? options = null, EvidencePreservation? preservation = null) =>
        new(factory.Services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options ?? new RetentionOptions { Enabled = true }),
            preservation ?? factory.Services.GetRequiredService<EvidencePreservation>(), new FakeClock(at),
            NullLogger<PendingOriginalsService>.Instance);

    private Task<int> LiveAsync(Guid id) => WithDb(db => db.CapturedEvidence.CountAsync(e => e.KycSessionId == id && e.DeletedAt == null));
    private async Task<PendingOriginalsDto?> ListedAsync(Guid id, DateTimeOffset at, bool approachingOnly = false) =>
        (await Service(at).ListAsync(approachingOnly, default)).Cases.SingleOrDefault(c => c.SessionId == id);

    [Fact]
    public async Task Originals_are_deleted_after_30_days_without_activity_and_the_case_stays_pending()
    {
        var (id, _) = await PendingReviewAsync();
        var session = await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id));

        await Service(Day(29.9)).RunDueAsync(default);
        Assert.Equal((3, 3), (await LiveAsync(id), FileCount(id)));

        await Service(Day(30.1)).RunDueAsync(default);
        Assert.Equal((0, 0), (await LiveAsync(id), FileCount(id)));
        var after = await WithDb(db => db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == id));
        Assert.Equal((session.Status, session.Outcome, session.ReviewStatus), (after.Status, after.Outcome, after.ReviewStatus));

        // The minimal record: the rows, one event and one audit entry. No final-decision purge, nothing minimised.
        var rows = await WithDb(db => db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == id).ToListAsync());
        Assert.All(rows, e => { Assert.Equal("system:retention", e.DeletedBy); Assert.Contains("30 days", e.DeletionReason); });
        Assert.Equal(1, await AuditAsync("PENDING_ORIGINALS_DELETED", id));
        Assert.Equal(1, await WithDb(db => db.KycSessionEvents.CountAsync(e => e.KycSessionId == id && e.EventType == KycEventType.EVIDENCE_DELETED)));
        Assert.False(await WithDb(db => db.CasePurges.AnyAsync(p => p.KycSessionId == id)));
        Assert.False(await WithDb(db => db.RestrictedIdentifiers.AnyAsync(x => x.KycSessionId == id)));
        Assert.False(await WithDb(db => db.DocumentOcrTexts.AnyAsync(t => t.KycSessionId == id && t.UnmaskedCiphertext != null)));

        await Service(Day(60)).RunDueAsync(default); // repeating changes nothing
        Assert.Equal(1, await AuditAsync("PENDING_ORIGINALS_DELETED", id));
    }

    [Fact]
    public async Task Applicant_and_reviewer_activity_restart_the_period_and_system_events_do_not()
    {
        var (byReviewer, _) = await PendingReviewAsync();
        var (byApplicant, _) = await PendingReviewAsync();
        var (bySystem, _) = await PendingReviewAsync();
        await WithDb(async db =>
        {
            db.ReviewRecords.Add(new ReviewRecord
            {
                Id = Guid.NewGuid(), KycSessionId = byReviewer, Round = 1, Action = ReviewAction.COMMENT, Comment = "Synthetic note",
                ReviewerName = "admin", CreatedAt = Day(20),
            });
            db.KycSessionEvents.Add(new KycSessionEvent { KycSessionId = byApplicant, EventType = KycEventType.LIVENESS_CHALLENGE_ISSUED, OccurredAt = Day(20) });
            db.KycSessionEvents.Add(new KycSessionEvent { KycSessionId = bySystem, EventType = KycEventType.DOCUMENT_EXPIRY_CHECKED, OccurredAt = Day(20) });
            return await db.SaveChangesAsync();
        });

        await Service(Day(31)).RunDueAsync(default);
        Assert.Equal((3, 3, 0), (await LiveAsync(byReviewer), await LiveAsync(byApplicant), await LiveAsync(bySystem)));
        await Service(Day(50.1)).RunDueAsync(default);
        Assert.Equal((0, 0), (await LiveAsync(byReviewer), await LiveAsync(byApplicant)));
    }

    [Fact]
    public async Task Cases_approaching_the_date_are_flagged()
    {
        var (id, _) = await PendingReviewAsync();
        var early = (await ListedAsync(id, Day(20)))!;
        Assert.Equal((false, false, 3), (early.ApproachingExpiry, early.Overdue, early.LiveImages));
        Assert.Null(await ListedAsync(id, Day(20), approachingOnly: true));
        Assert.True((await ListedAsync(id, Day(23.5), approachingOnly: true))!.ApproachingExpiry);
        Assert.True((await ListedAsync(id, Day(31)))!.Overdue);

        var staff = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        var list = await (await staff.GetAsync("/api/admin/retention/pending-originals")).ReadAsync<PendingOriginalsListDto>();
        Assert.Equal((30, 7, true), (list.RetentionDays, list.WarningDays, list.DeletionActive));
        Assert.Contains(list.Cases, c => c.SessionId == id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync("/api/admin/retention/pending-originals")).StatusCode);
    }

    [Fact]
    public async Task An_extension_needs_an_administrator_and_a_justification_is_audited_and_holds_until_it_ends()
    {
        var (id, _) = await PendingReviewAsync();
        var url = $"/api/admin/sessions/{id}/originals-extension";
        var request = new ExtendOriginalsRequest("Synthetic: awaiting a second examiner", 30);
        var staff = await factory.LoginAsync("operator", KycApiFactory.OperatorPassword);
        var admin = await Admin();
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync(url, request)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, request with { Justification = "short" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, request with { Days = 31 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/api/admin/sessions/{Guid.NewGuid()}/originals-extension", request)).StatusCode);
        Assert.Equal(0, await AuditAsync("RETENTION_EXTENDED", id));
        (await admin.PostAsJsonAsync(url, request)).EnsureSuccessStatusCode();
        Assert.Equal(1, await AuditAsync("RETENTION_EXTENDED", id));

        // Given on day 25, for 30 days.
        var extended = await Service(Day(25)).ExtendAsync(id, request.Justification, 30, new AdminActor(null, "ws9-admin", null), default);
        Assert.Equal(Day(55), extended.DeleteAfter);
        await Service(Day(54.9)).RunDueAsync(default);
        Assert.Equal(3, await LiveAsync(id));
        var record = await WithDb(db => db.AdminAuditLogs.AsNoTracking().Where(a => a.Action == "RETENTION_EXTENDED" && a.EntityId == id.ToString())
            .OrderByDescending(a => a.Id).FirstAsync());
        Assert.Equal("ws9-admin", record.UserName);
        Assert.Contains(request.Justification, record.NewValue);
        await Service(Day(55.1)).RunDueAsync(default);
        Assert.Equal(0, await LiveAsync(id));

        var refused = await admin.PostAsJsonAsync(url, request);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("EXTENSION_NOT_APPLICABLE", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task No_setting_keeps_originals_beyond_30_days()
    {
        var (id, _) = await PendingReviewAsync();
        await Service(Day(31), new RetentionOptions { Enabled = true, PendingOriginalRetentionDays = 900 }).RunDueAsync(default);
        Assert.Equal(0, await LiveAsync(id));
    }

    [Fact]
    public async Task Historical_decided_cancelled_and_expired_cases_are_left_alone()
    {
        var (historical, _) = await PendingReviewAsync();
        await MakeHistoricalAsync(historical);
        var (cancelled, _) = await PendingReviewAsync();
        var (expired, _) = await PendingReviewAsync();
        var (decided, _) = await PendingReviewAsync();
        await WithDb(db => db.KycSessions.Where(s => s.Id == cancelled).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.CANCELLED)));
        await WithDb(db => db.KycSessions.Where(s => s.Id == expired).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.EXPIRED)));
        await WithDb(db => db.KycSessions.Where(s => s.Id == decided).ExecuteUpdateAsync(u => u.SetProperty(s => s.Outcome, VerificationOutcome.REVIEW_APPROVED)));

        await Service(Day(400)).RunDueAsync(default);

        foreach (var id in new[] { historical, cancelled, expired, decided })
        {
            Assert.Equal((3, 3), (await LiveAsync(id), FileCount(id)));
            Assert.Null(await ListedAsync(id, Day(400)));
        }
        var refused = await Assert.ThrowsAsync<Kyc.API.Services.Workflow.WorkflowViolationException>(() =>
            Service(Day(1)).ExtendAsync(historical, "Synthetic justification", 5, new AdminActor(null, "ws9", null), default));
        Assert.Equal("EXTENSION_NOT_APPLICABLE", refused.Code);
    }

    [Fact]
    public async Task Nothing_is_deleted_under_preservation_or_with_retention_off()
    {
        var (id, _) = await PendingReviewAsync();
        // Only the name is read from this connection string; nothing connects to it.
        var preserved = new EvidencePreservation(@"Server=(localdb)\none;Database=EKyc_OcrDemo", factory.StoragePath);
        Assert.Equal(0, await Service(Day(400), preservation: preserved).RunDueAsync(default));
        Assert.Equal(0, await Service(Day(400), new RetentionOptions { Enabled = false }).RunDueAsync(default));
        Assert.False((await Service(Day(400), preservation: preserved).ListAsync(false, default)).DeletionActive);
        Assert.Equal((3, 3), (await LiveAsync(id), FileCount(id)));
    }

    [Fact]
    public async Task A_delete_that_fails_stays_on_record_as_held_and_is_retried_and_a_missing_file_is_said_to_be_missing()
    {
        var (id, _) = await PendingReviewAsync();
        var missing = await WithDb(db => db.CapturedEvidence.AsNoTracking().FirstAsync(e => e.KycSessionId == id && e.EvidenceType == EvidenceType.DOCUMENT_BACK));
        File.Delete(Path.Combine(factory.StoragePath, missing.StorageKey));
        factory.Faults.FailDeletesContaining = "selfie_";

        await Service(Day(31)).RunDueAsync(default);
        Assert.Equal((1, 1), (await LiveAsync(id), FileCount(id)));
        var gone = await WithDb(db => db.CapturedEvidence.AsNoTracking().SingleAsync(e => e.Id == missing.Id));
        Assert.Contains("already missing", gone.DeletionReason);

        factory.Faults.FailDeletesContaining = null;
        await Service(Day(31)).RunDueAsync(default);
        Assert.Equal((0, 0), (await LiveAsync(id), FileCount(id)));
    }
}
