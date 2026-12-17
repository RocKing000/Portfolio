using System.Net;
using Kyc.API.Contracts.V1;
using Kyc.API.Data;
using Kyc.API.Models;
using Kyc.API.Services.Assurance;
using Kyc.API.Services.Validation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kyc.Tests.Integration;

/// <summary>
/// AD-3 on the two ways a person can approve. The gate is the product's. The direct approval and the exception request use the
/// product's AD-11 policy. The second approval needs a request already pending, which that policy would never have allowed, so
/// the request alone is made under a permissive one; the approval is then judged by the product's policy.
/// </summary>
public sealed class SpokenResponseGateTests(SwitchableEligibilityFactory factory) : IClassFixture<SwitchableEligibilityFactory>
{
    private const string Spoken = "ASSESSMENT_SPOKEN_RESPONSE_UNAVAILABLE";

    private async Task<(Guid Id, HttpClient Admin)> InReviewAsync()
    {
        await factory.ApproverAsync();
        var (state, _) = await factory.ManualReviewSessionAsync();
        return (state.Id, await factory.LoginAsync("admin", KycApiFactory.AdminPassword));
    }

    private async Task AssertNotApprovedAsync(Guid id)
    {
        using var scope = factory.Services.CreateScope();
        var session = await scope.ServiceProvider.GetRequiredService<KycDbContext>().KycSessions.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal((ReviewStatus.PENDING, VerificationOutcome.MANUAL_REVIEW), (session.ReviewStatus, session.Outcome));
    }

    private static async Task RefusedAsync(HttpResponseMessage response, params string[] expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Conflict, $"{response.StatusCode}: {body}");
        Assert.All(expected, code => Assert.Contains(code, body));
    }

    [Fact]
    public async Task The_case_is_blocked_and_neither_a_direct_approval_nor_an_exception_request_gets_past_it()
    {
        factory.Permissive = false;
        var (id, admin) = await InReviewAsync();
        Assert.Contains(Spoken, await admin.BlockerIdsAsync(id));

        await RefusedAsync(await admin.ReviewAsync(id, ReviewAction.APPROVE, evidence: await factory.CurrentEvidenceAsync(id)), "EXCEPTION_REQUIRED");
        await RefusedAsync(await factory.RequestExceptionAsync(admin, id), "NON_WAIVABLE_CONTROL", Spoken);
        await AssertNotApprovedAsync(id);
    }

    [Fact]
    public async Task A_pending_request_cannot_be_approved_over_it_by_a_second_approver()
    {
        var (id, admin) = await InReviewAsync();
        factory.Permissive = true;
        (await factory.RequestExceptionAsync(admin, id)).EnsureSuccessStatusCode();
        factory.Permissive = false;

        var approver = await factory.ApproverAsync();
        var response = await approver.ReviewAsync(id, ReviewAction.APPROVE_EXCEPTION, evidence: await factory.CurrentEvidenceAsync(id));

        await RefusedAsync(response, "NON_WAIVABLE_CONTROL", Spoken);
        await AssertNotApprovedAsync(id);
    }
}

/// <summary>The product's AD-11 policy, unless a test says otherwise for the moment a request is made.</summary>
public sealed class SwitchableEligibilityFactory : KycApiFactory
{
    public bool Permissive { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.Replace(ServiceDescriptor.Singleton<IExceptionEligibility>(new Policy(this))));
    }

    private sealed class Policy(SwitchableEligibilityFactory factory) : IExceptionEligibility
    {
        public bool Permits(DetailFinding? finding) => factory.Permissive || new ExceptionEligibility().Permits(finding);
    }
}
