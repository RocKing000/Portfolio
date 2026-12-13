using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.Interfaces;
using Kyc.API.Services;
using Kyc.API.Services.Ocr;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kyc.Tests;

/// <summary>The retention sweep as the maintenance service runs it, with a test clock and test periods.</summary>
public static class RetentionJobs
{
    public static EvidenceRetentionJob Create(IServiceProvider sp, RetentionOptions options, TimeProvider clock) =>
        new(sp.GetRequiredService<KycDbContext>(), sp.GetRequiredService<IEvidenceStorage>(), sp.GetRequiredService<IAuditService>(),
            sp.GetRequiredService<IDocumentOcrService>(), Expired(sp, options, clock),
            sp.GetRequiredService<EvidencePreservation>(), Options.Create(options), clock,
            NullLogger<EvidenceRetentionJob>.Instance);

    public static ExpiredEvidenceService Expired(IServiceProvider sp, RetentionOptions options, TimeProvider clock) =>
        new(sp.GetRequiredService<IServiceScopeFactory>(), Options.Create(options),
            sp.GetRequiredService<EvidencePreservation>(), clock, NullLogger<ExpiredEvidenceService>.Instance);
}
