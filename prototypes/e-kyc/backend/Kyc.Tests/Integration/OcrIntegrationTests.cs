using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Entities;
using Kyc.API.Models;
using Kyc.API.Services;
using Kyc.API.Services.Ocr;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Kyc.API.Configuration;
using Kyc.API.Interfaces;

namespace Kyc.Tests.Integration;

/// <summary>
/// Phase 2 OCR through the real API, database and masking policy. The processing service is the in-process fake, which
/// behaves like the real one at the contract level (full non-Aadhaar identifiers in, Aadhaar already masked).
/// </summary>
[Collection("ocr")]
public class OcrIntegrationTests(RetainedEvidenceFactory factory) : IClassFixture<RetainedEvidenceFactory>, IAsyncLifetime
{
    // Legacy compatibility set: this class's subject is the single-document station path (decision D6 keeps it for stored cases).
    public Task InitializeAsync() => factory.UseLegacyWorkflowAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    public static readonly TheoryData<string> DocumentTypes = new() { "AADHAAR", "PAN", "PASSPORT", "DRIVING_LICENSE", "VOTER_ID" };

    private static readonly Dictionary<string, string> ExpectedMask = new()
    {
        ["AADHAAR"] = "XXXX XXXX 0124", ["PAN"] = "XXXXXX234E", ["PASSPORT"] = "XXXX6543",
        ["DRIVING_LICENSE"] = "XXXXXXXXXXX2345", ["VOTER_ID"] = "XXXXXX4567",
    };

    private Task<HttpClient> Admin() => factory.LoginAsync("admin", KycApiFactory.AdminPassword);
    private Task<HttpClient> Operator() => factory.LoginAsync("operator", KycApiFactory.OperatorPassword);

    private async Task<T> WithDb<T>(Func<KycDbContext, Task<T>> f)
    {
        using var scope = factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<KycDbContext>());
    }

    private void Reset(string? type = "PAN", string action = "PROCEED")
    {
        factory.AssumeModelsApproved = true; // what follows a pass is under test; the gate has its own tests
        var p = factory.Processing;
        p.Outcome = "SUCCESS";
        p.AnalyzeDocumentType = type;
        p.AnalyzeAction = action;
        p.AnalyzeRejectReason = null;
        p.AnalyzeFullAadhaarVisible = false;
        p.AnalyzeDlValidTill = "2039-03-14";
        p.AnalyzeExpiryOverride = null;
        p.UnavailableOnNextFraud = false;
    }

    /// <summary>Runs a session through document + selfie capture; returns the final state.</summary>
    private async Task<(SessionStateDto State, HttpClient Client)> RunAsync(bool back = true, bool selfie = true)
    {
        var (state, client) = await factory.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();
        var s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_FRONT)).ReadAsync<SessionStateDto>();
        if (back && s.ExpectedCapture == EvidenceType.DOCUMENT_BACK)
            s = await (await client.CaptureAsync(state.Id, EvidenceType.DOCUMENT_BACK)).ReadAsync<SessionStateDto>();
        if (selfie && s.ExpectedCapture == EvidenceType.SELFIE)
            s = await (await client.CaptureAsync(state.Id, EvidenceType.SELFIE)).ReadAsync<SessionStateDto>();
        return (s, client);
    }

    // the five document types, masked everywhere

    [Theory]
    [MemberData(nameof(DocumentTypes))]
    public async Task Each_document_type_is_extracted_masked_and_never_leaks(string type)
    {
        Reset(type);
        var logStart = factory.Logs.Lines.Count;
        var (final, client) = await RunAsync();
        Assert.Equal(SessionStatus.COMPLETED, final.Status);
        Assert.Equal(type, final.DocumentType);

        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{final.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Equal(type, ocr.DocumentType);
        Assert.Equal("OCR: text extracted, not verified", ocr.VerificationLabel);
        Assert.Equal(MaskingPolicyRegistry.Version, ocr.MaskingPolicyVersion);
        Assert.False(ocr.CanUnmask);
        var primary = ocr.Fields.Single(f => f.IsPrimaryIdentifier);
        Assert.Null(primary.Value);
        Assert.Equal(ExpectedMask[type], primary.MaskedValue);
        Assert.Equal("SAMPLE PERSON", ocr.Fields.Single(f => f.Name == "name").Value);
        Assert.Equal("BACK", ocr.Fields.Single(f => f.Name == "address").Side);

        // Leakage: every API response an applicant or staff member can obtain for this session.
        var admin = await Admin();
        var bodies = new List<string>();
        foreach (var url in new[] { $"/api/kyc/sessions/{final.Id}", $"/api/kyc/sessions/{final.Id}/result",
                     $"/api/kyc/sessions/{final.Id}/events", $"/api/kyc/sessions/{final.Id}/ocr" })
            bodies.Add(await client.GetStringAsync(url));
        foreach (var url in new[] { $"/api/admin/sessions/{final.Id}", $"/api/admin/sessions/{final.Id}/ocr", "/api/admin/sessions",
                     "/api/admin/dashboard", "/api/admin/audit-logs?pageSize=200", "/api/reviews/queue",
                     "/api/admin/document-types", "/api/admin/ocr-configuration" })
        {
            var r = await admin.GetAsync(url);
            Assert.True(r.IsSuccessStatusCode, $"{url} -> {r.StatusCode}");
            bodies.Add(await r.Content.ReadAsStringAsync());
        }
        AssertAbsent(FakeProcessingClient.FullIdentifiers[type], bodies.ToArray());
        Assert.Contains(bodies, b => b.Contains(ExpectedMask[type]));

        // Persistence: no text column of any table holds the identifier (RestrictedIdentifiers holds ciphertext only).
        await AssertNotInDatabaseAsync(FakeProcessingClient.FullIdentifiers[type]);
        // Logs written during this journey.
        AssertAbsent(FakeProcessingClient.FullIdentifiers[type], string.Join("\n", factory.Logs.Lines.Skip(logStart)));

        var stored = await WithDb(db => db.RestrictedIdentifiers.CountAsync(x => x.KycSessionId == final.Id));
        Assert.Equal(type == "AADHAAR" ? 0 : 1, stored); // Aadhaar: never stored beyond the last 4 digits
    }

    private static void AssertAbsent(string identifier, params string[] texts)
    {
        var normalised = MaskingPolicyService.Normalise(identifier);
        foreach (var t in texts)
        {
            Assert.DoesNotContain(identifier, t, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(normalised, MaskingPolicyService.Normalise(t), StringComparison.Ordinal);
        }
    }

    private async Task AssertNotInDatabaseAsync(string identifier)
    {
        var needle = MaskingPolicyService.Normalise(identifier);
        var hits = await WithDb(async db =>
        {
            var conn = db.Database.GetDbConnection();
            await conn.OpenAsync();
            var columns = new List<(string Table, string Column)>();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS " +
                                  "WHERE DATA_TYPE IN ('nvarchar','varchar','nchar','char','ntext','text') AND TABLE_NAME <> '__EFMigrationsHistory'";
                await using var rd = await cmd.ExecuteReaderAsync();
                while (await rd.ReadAsync()) columns.Add((rd.GetString(0), rd.GetString(1)));
            }
            var found = new List<string>();
            foreach (var (table, column) in columns)
            {
                await using var cmd = conn.CreateCommand();
                // Normalised comparison: separators removed, upper-cased.
                cmd.CommandText = $"SELECT COUNT(*) FROM [{table}] WHERE UPPER(REPLACE(REPLACE(REPLACE(REPLACE(CAST([{column}] AS nvarchar(max)),' ',''),'-',''),'/',''),'.','')) LIKE @p";
                var p = cmd.CreateParameter();
                p.ParameterName = "@p";
                p.Value = $"%{needle}%";
                cmd.Parameters.Add(p);
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0) found.Add($"{table}.{column}");
            }
            // Binary columns: the ciphertext must not contain the plaintext either.
            var cipherHits = (await db.RestrictedIdentifiers.AsNoTracking().Select(x => x.Ciphertext).ToListAsync())
                .Count(c => Encoding.UTF8.GetString(c).Contains(needle));
            if (cipherHits > 0) found.Add("RestrictedIdentifiers.Ciphertext (plaintext!)");
            return found;
        });
        Assert.Empty(hits);
    }

    // workflow decisions

    [Fact]
    public async Task Retry_recommendation_fails_the_station_with_a_value_free_message()
    {
        Reset("PAN", "RETRY");
        var (s, _) = await RunAsync(selfie: false);
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, s.CurrentStation); // back to recapture, within the retry limit
        Assert.Contains("could not be read reliably", s.StatusMessage);
        Assert.DoesNotContain("SAMPLE", s.StatusMessage);
    }

    [Fact]
    public async Task Manual_review_recommendation_routes_the_session_to_review()
    {
        Reset("VOTER_ID", "MANUAL_REVIEW");
        var (s, client) = await RunAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        var result = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/result")).ReadAsync<KycResultDto>();
        Assert.Contains("NAME_MEDIUM_CONFIDENCE", result.Ocr!.ReviewReasons);
        Assert.Contains(result.Checks, c => c.CheckType == CheckType.OCR && c.Status == CheckStatus.WARNING);
    }

    [Fact]
    public async Task Full_aadhaar_visible_goes_to_review_with_guidance_and_keeps_only_last_four()
    {
        Reset("AADHAAR");
        factory.Processing.AnalyzeFullAadhaarVisible = true;
        var (s, client) = await RunAsync();
        Assert.Equal(SessionStatus.MANUAL_REVIEW, s.Status);
        var ocr = await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/ocr")).ReadAsync<OcrResultDto>();
        Assert.Contains("FULL_AADHAAR_VISIBLE", ocr.ReviewReasons);
        Assert.Contains(ocr.Guidance, g => g.Contains("masked Aadhaar"));
        Assert.Equal("FULL_NUMBER_VISIBLE", ocr.Fields.Single(f => f.Name == "aadhaarFormat").Value);
        Assert.Equal("XXXX XXXX 0124", ocr.Fields.Single(f => f.IsPrimaryIdentifier).MaskedValue);
        await AssertNotInDatabaseAsync(FakeProcessingClient.FullIdentifiers["AADHAAR"]);
    }

    [Fact]
    public async Task Unsupported_document_and_rejected_image_ask_for_a_new_capture()
    {
        Reset(type: null);
        var (s, _) = await RunAsync(selfie: false);
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, s.CurrentStation);
        Assert.Contains("supported identity document", s.StatusMessage);

        Reset();
        factory.Processing.AnalyzeRejectReason = "IMAGE_TOO_DARK";
        (s, _) = await RunAsync(selfie: false);
        Assert.Equal(StationKey.DOCUMENT_CAPTURE, s.CurrentStation);
        Assert.Contains("too dark", s.StatusMessage);
    }

    [Fact]
    public async Task Reprocessing_after_an_outage_reuses_the_stored_ocr_result()
    {
        Reset("PASSPORT");
        factory.Processing.UnavailableOnNextFraud = true;
        var before = factory.Processing.AnalyzeCalls;
        var (s, client) = await RunAsync(selfie: false);
        Assert.True(s.ProcessingPending);
        Assert.Equal(1, factory.Processing.AnalyzeCalls - before);

        s = await (await client.PostAsync($"/api/kyc/sessions/{s.Id}/process", null)).ReadAsync<SessionStateDto>();
        Assert.False(s.ProcessingPending);
        Assert.Equal(StationKey.SELFIE_CAPTURE, s.CurrentStation);
        Assert.Equal(1, factory.Processing.AnalyzeCalls - before); // not re-run
        Assert.Equal(1, await WithDb(db => db.DocumentOcrResults.CountAsync(r => r.KycSessionId == s.Id)));
        var checks = (await (await client.GetAsync($"/api/kyc/sessions/{s.Id}/result")).ReadAsync<KycResultDto>()).Checks;
        Assert.Contains(checks, c => c.CheckType == CheckType.MRZ && c.Status == CheckStatus.PASSED);
    }

    [Fact]
    public async Task Ocr_runs_once_per_image_with_front_and_back_in_one_call()
    {
        Reset("DRIVING_LICENSE");
        var before = factory.Processing.AnalyzeRequests.Count;
        await RunAsync();
        var request = factory.Processing.AnalyzeRequests.Skip(before).Single();
        Assert.Equal(["FRONT", "BACK"], request.Images.Select(i => i.Side));
        Assert.Null(request.DocumentTypeHint); // the type comes from the document text
    }

    [Fact]
    public async Task Legacy_phase1_ocr_rows_are_masked_when_read()
    {
        Reset();
        var (s, client) = await RunAsync();
        await WithDb(async db =>
        {
            db.DocumentOcrResults.RemoveRange(db.DocumentOcrResults.Where(r => r.KycSessionId == s.Id));
            foreach (var r in db.VerificationResults.Where(r => r.KycSessionId == s.Id && r.CheckType == CheckType.OCR)) r.IsCurrent = false;
            db.VerificationResults.Add(new VerificationResult
            {
                Id = Guid.NewGuid(), KycSessionId = s.Id, Station = StationKey.DOCUMENT_VERIFICATION, CheckType = CheckType.OCR,
                Status = CheckStatus.PASSED, IsMock = true, Attempt = 1, CreatedAt = DateTimeOffset.UtcNow,
                ResultJson = """{"status":"SUCCESS","isMock":true,"documentType":"PAN","side":"FRONT","extractedData":{"name":"SAMPLE PERSON","documentNumber":"ABCDE1234F"},"confidence":{"name":0.9}}""",
            });
            return await db.SaveChangesAsync();
        });
        var body = await client.GetStringAsync($"/api/kyc/sessions/{s.Id}/result");
        Assert.Contains("XXXXXX234F", body);
        Assert.DoesNotContain("ABCDE1234F", body);
    }

    // unmask (option B) and purge

    private async Task<(SessionStateDto State, OcrResultDto Ocr)> CompletedAsync(string type)
    {
        Reset(type);
        var (s, _) = await RunAsync();
        var admin = await Admin();
        var list = await (await admin.GetAsync($"/api/admin/sessions/{s.Id}/ocr")).ReadAsync<List<OcrResultDto>>();
        return (s, list.Single(r => r.IsCurrent));
    }

    private static Task<HttpResponseMessage> UnmaskAsync(HttpClient c, Guid session, OcrResultDto ocr, string reason = "Reviewer comparing the document image") =>
        c.PostAsJsonAsync($"/api/admin/sessions/{session}/ocr/{ocr.Id}/unmask",
            new UnmaskIdentifierRequest(ocr.Fields.Single(f => f.IsPrimaryIdentifier).Name, reason));

    [Fact]
    public async Task Administrator_can_unmask_with_a_reason_and_it_is_audited_without_the_value()
    {
        var (s, ocr) = await CompletedAsync("PAN");
        Assert.True(ocr.CanUnmask);
        var admin = await Admin();
        var r = await UnmaskAsync(admin, s.Id, ocr);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("no-store", r.Headers.CacheControl!.ToString());
        var body = await r.ReadAsync<UnmaskIdentifierResponse>();
        Assert.Equal("ABCPD1234E", body.Value);
        Assert.True(body.ExpiresInSeconds > 0);

        var audit = await WithDb(db => db.AdminAuditLogs.AsNoTracking()
            .Where(a => a.EntityId == ocr.Id.ToString() && a.Action == "IDENTIFIER_UNMASKED").ToListAsync());
        var entry = Assert.Single(audit);
        Assert.Equal("admin", entry.UserName);
        Assert.Contains("Reviewer comparing", entry.NewValue);
        Assert.DoesNotContain("ABCPD1234E", entry.NewValue);
        AssertAbsent("ABCPD1234E", factory.Logs.All);
    }

    [Fact]
    public async Task Unmask_is_refused_for_operators_anonymous_and_applicants()
    {
        var (s, ocr) = await CompletedAsync("VOTER_ID");
        var op = await Operator();
        Assert.False((await (await op.GetAsync($"/api/admin/sessions/{s.Id}/ocr")).ReadAsync<List<OcrResultDto>>()).Single().CanUnmask);
        Assert.Equal(HttpStatusCode.Forbidden, (await UnmaskAsync(op, s.Id, ocr)).StatusCode);
        Assert.Equal(1, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.EntityId == ocr.Id.ToString()
            && a.Action == "IDENTIFIER_UNMASK_DENIED" && a.UserName == "operator")));

        Assert.Equal(HttpStatusCode.Unauthorized, (await UnmaskAsync(factory.CreateClient(), s.Id, ocr)).StatusCode);
        var (_, applicant) = await factory.NewSessionAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await UnmaskAsync(applicant, s.Id, ocr)).StatusCode);
    }

    [Fact]
    public async Task Unmask_requires_a_reason_and_never_works_for_aadhaar()
    {
        var (s, ocr) = await CompletedAsync("DRIVING_LICENSE");
        var admin = await Admin();
        Assert.Equal(HttpStatusCode.BadRequest, (await UnmaskAsync(admin, s.Id, ocr, reason: "short")).StatusCode);

        var (sa, aadhaar) = await CompletedAsync("AADHAAR");
        Assert.False(aadhaar.CanUnmask);
        var r = await UnmaskAsync(admin, sa.Id, aadhaar);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("IDENTIFIER_NOT_UNMASKABLE", await r.Content.ReadAsStringAsync());
        Assert.Equal(1, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.EntityId == aadhaar.Id.ToString()
            && a.Action == "IDENTIFIER_UNMASK_DENIED")));
    }

    [Fact]
    public async Task Deleting_the_images_purges_the_stored_identifier()
    {
        var (s, ocr) = await CompletedAsync("PASSPORT");
        var admin = await Admin();
        (await admin.PostAsJsonAsync($"/api/admin/sessions/{s.Id}/evidence/deletions",
            new DeleteEvidenceRequest("Applicant requested erasure", null))).EnsureSuccessStatusCode();

        Assert.Equal(0, await WithDb(db => db.RestrictedIdentifiers.CountAsync(x => x.KycSessionId == s.Id)));
        Assert.Equal(1, await WithDb(db => db.AdminAuditLogs.CountAsync(a => a.EntityId == ocr.Id.ToString() && a.Action == "IDENTIFIER_PURGED")));
        var r = await UnmaskAsync(admin, s.Id, ocr);
        Assert.Equal(HttpStatusCode.Gone, r.StatusCode);
        var masked = await (await admin.GetAsync($"/api/admin/sessions/{s.Id}/ocr")).ReadAsync<List<OcrResultDto>>();
        Assert.False(masked.Single().CanUnmask);
        Assert.Equal("XXXX6543", masked.Single().Fields.Single(f => f.IsPrimaryIdentifier).MaskedValue); // masked data stays
    }

    [Fact]
    public async Task Retention_purge_also_removes_stored_identifiers()
    {
        var (s, _) = await CompletedAsync("PAN");
        using var scope = factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var job = RetentionJobs.Create(sp, new RetentionOptions { EvidenceRetentionDays = 30 }, new FakeClock(DateTimeOffset.UtcNow.AddDays(31)));
        await job.RunOnceAsync(default);
        Assert.Equal(0, await WithDb(db => db.RestrictedIdentifiers.CountAsync(x => x.KycSessionId == s.Id)));
    }

    // read-only configuration

    [Fact]
    public async Task Document_types_and_ocr_configuration_are_read_only()
    {
        var admin = await Admin();
        var types = await (await admin.GetAsync("/api/admin/document-types")).ReadAsync<DocumentTypesDto>();
        Assert.Equal(5, types.Documents.Count);
        Assert.False(types.Documents.Single(d => d.Id == "AADHAAR").Unmaskable);
        Assert.Equal(MaskingPolicyRegistry.Version, types.MaskingPolicyVersion);

        var cfg = await (await admin.GetAsync("/api/admin/ocr-configuration")).ReadAsync<OcrConfigurationDto>();
        Assert.False(cfg.MaskingCanBeDisabled);
        Assert.Equal(["Administrator"], cfg.UnmaskRoles);
        Assert.Equal("READY", cfg.EngineState);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.PostAsJsonAsync("/api/admin/document-types", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await admin.PutAsJsonAsync("/api/admin/ocr-configuration", new { })).StatusCode);
    }
}
