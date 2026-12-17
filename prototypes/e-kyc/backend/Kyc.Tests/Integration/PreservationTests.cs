using System.Net;
using System.Net.Http.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Interfaces;
using Kyc.API.Models;
using Kyc.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kyc.Tests.Integration;

/// <summary>A host whose evidence folder holds the preservation file, with every deletion setting switched on.</summary>
public sealed class PreservedFactory : KycApiFactory
{
    protected override bool ExceptionsUnrestricted => true;

    public PreservedFactory()
    {
        Directory.CreateDirectory(StoragePath);
        File.WriteAllText(Path.Combine(StoragePath, EvidencePreservation.HoldFileName), "test");
    }

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["Retention:Enabled"] = "true",
        ["Retention:PurgeWorkerEnabled"] = "true",
        ["Retention:PurgeRawOnFinalDecision"] = "true",
    };
}

public sealed class PreservationTests(PreservedFactory factory) : IClassFixture<PreservedFactory>
{
    private static byte[][] Files(KycApiFactory f) =>
        Directory.EnumerateFiles(f.StoragePath, "*.enc", SearchOption.AllDirectories).Order().Select(File.ReadAllBytes).ToArray();

    private static RetentionOptions Bound(params (string Key, string? Value)[] settings)
    {
        var o = new RetentionOptions();
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)).Build()
            .GetSection(RetentionOptions.Section).Bind(o);
        return o;
    }

    private static RetentionOptions Effective(RetentionOptions o, string? database, string? storage = null)
    {
        var connection = database is null ? null : $@"Server=(localdb)\MSSQLLocalDB;Database={database};Trusted_Connection=True";
        new EvidencePreservation.RetentionOverride(new EvidencePreservation(connection, storage ?? Path.GetTempPath())).PostConfigure(null, o);
        return o;
    }

    [Fact]
    public void A_missing_setting_deletes_nothing_and_an_invalid_one_stops_the_start()
    {
        var o = Effective(Bound(), "SomeOtherDatabase");
        Assert.Equal((false, false, false), (o.Enabled, o.PurgeRawOnFinalDecision, o.PurgeWorkerEnabled));
        Assert.Throws<InvalidOperationException>(() => Bound(("Retention:Enabled", "yes please")));
        // The master switch: off means the purge after a decision is off too, whatever its own setting says.
        var off = Effective(Bound(("Retention:Enabled", "false"), ("Retention:PurgeRawOnFinalDecision", "true"),
            ("Retention:PurgeWorkerEnabled", "true")), "SomeOtherDatabase");
        Assert.Equal((false, false), (off.PurgeRawOnFinalDecision, off.PurgeWorkerEnabled));
    }

    [Theory]
    [InlineData("EKyc")]
    [InlineData("ekyc")]
    [InlineData("EKyc_OcrDemo")]
    [InlineData("")]
    [InlineData(null)]
    public void Environment_variables_cannot_switch_retention_on_for_the_preserved_database(string? database)
    {
        // A prefix keeps these away from other test hosts; the product reads the same keys without it.
        var names = new[] { "Retention__Enabled", "Retention__PurgeWorkerEnabled", "Retention__PurgeRawOnFinalDecision" };
        foreach (var n in names) Environment.SetEnvironmentVariable("EKYCTEST_" + n, "true");
        try
        {
            var o = new RetentionOptions();
            new ConfigurationBuilder().AddEnvironmentVariables("EKYCTEST_").Build().GetSection(RetentionOptions.Section).Bind(o);
            Assert.True(o.Enabled);
            Effective(o, database);
            Assert.Equal((false, false, false), (o.Enabled, o.PurgeRawOnFinalDecision, o.PurgeWorkerEnabled));
        }
        finally { foreach (var n in names) Environment.SetEnvironmentVariable("EKYCTEST_" + n, null); }
    }

    [Fact]
    public void Preservation_follows_the_database_name_or_the_hold_file_and_no_setting()
    {
        var empty = Directory.CreateTempSubdirectory("ekyc-hold-").FullName;
        try
        {
            string Db(string name) => $@"Server=(localdb)\MSSQLLocalDB;Initial Catalog={name};Trusted_Connection=True";
            Assert.False(new EvidencePreservation(Db("EKyc_Disposable"), empty).Active);
            Assert.True(new EvidencePreservation(Db("EKyc"), empty).Active);
            Assert.True(new EvidencePreservation(Db("EKyc_OcrDemo"), empty).Active);
            Assert.True(new EvidencePreservation(Db("ekyc_ocrdemo"), empty).Active);
            Assert.True(new EvidencePreservation("this is not a connection string", empty).Active);
            File.WriteAllText(Path.Combine(empty, EvidencePreservation.HoldFileName), "x");
            Assert.True(new EvidencePreservation(Db("EKyc_Disposable"), empty).Active);
        }
        finally { Directory.Delete(empty, true); }
    }

    [Fact]
    public async Task Under_preservation_no_route_deletes_a_file_even_with_everything_switched_on()
    {
        var (state, _) = await factory.ManualReviewSessionAsync();
        var before = Files(factory);
        Assert.NotEmpty(before);

        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var decided = await factory.ApproveByExceptionAsync(admin, state.Id);
        decided.EnsureSuccessStatusCode();
        var delete = await admin.PostAsJsonAsync($"/api/admin/sessions/{state.Id}/evidence/deletions",
            new DeleteEvidenceRequest("synthetic request", null), ApiHelpers.Json);
        Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
        Assert.Contains("EVIDENCE_PRESERVED", await delete.Content.ReadAsStringAsync());

        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<KycDbContext>();
        var everything = new RetentionOptions { Enabled = true, EvidenceRetentionDays = 0, SupersededEvidenceRetentionDays = 0, ExpiredSessionRetentionDays = 0 };
        var later = new FakeClock(DateTimeOffset.UtcNow.AddYears(1));
        Assert.Equal(0, await RetentionJobs.Create(services, everything, later).RunOnceAsync(default));
        Assert.Equal(0, await RetentionJobs.Expired(services, everything, later).RunDueAsync(default));
        Assert.Equal(0, await services.GetRequiredService<CasePurgeService>().RunDueAsync(default));
        var key = db.CapturedEvidence.First(e => e.KycSessionId == state.Id).StorageKey;
        await Assert.ThrowsAsync<EvidencePreservedException>(() => services.GetRequiredService<IEvidenceStorage>().DeleteAsync(key));

        Assert.Equal(before, Files(factory));
        Assert.All(db.CapturedEvidence.AsNoTracking().Where(e => e.KycSessionId == state.Id).ToList(), e => Assert.Null(e.DeletedAt));
    }

    [Fact]
    public async Task Preservation_is_reported_by_health_and_the_start_log()
    {
        var health = await factory.CreateClient().GetStringAsync("/health");
        Assert.Contains("Evidence preservation is active", health);
        Assert.Contains(factory.Logs.Lines, l => l.Contains("EVIDENCE PRESERVATION IS ACTIVE"));
    }

    [Fact]
    public async Task Starting_does_not_rewrite_a_stored_file()
    {
        var (state, _) = await factory.ManualReviewSessionAsync();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var key = db.CapturedEvidence.First(e => e.KycSessionId == state.Id).StorageKey;
        var path = Path.Combine(factory.StoragePath, key);
        byte[] plain = [0xFF, 0xD8, 0xFF, 1, 2, 3];
        await File.WriteAllBytesAsync(path, plain);
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<EvidenceEncryptionMigrator>().RunAsync(default));
        Assert.Equal(plain, await File.ReadAllBytesAsync(path));
    }
}

/// <summary>A preserved database that is one migration behind.</summary>
public sealed class PendingMigrationFactory : KycApiFactory
{
    private readonly string _connection =
        $@"Server={Kyc.Tests.TestSql.Server};Database=EKyc_Test_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True";
    private readonly bool _allow;

    public PendingMigrationFactory() : this(false) { }
    private PendingMigrationFactory(bool allow) => _allow = allow;

    public static PendingMigrationFactory Create(bool allow) => new(allow);

    protected override IReadOnlyDictionary<string, string?> ExtraSettings => new Dictionary<string, string?>
    {
        ["ConnectionStrings:KycDatabase"] = _connection,
        ["Preservation:AllowMigrations"] = _allow ? "true" : "false",
    };

    public KycDbContext Context() => new(new DbContextOptionsBuilder<KycDbContext>().UseSqlServer(_connection).Options, TimeProvider.System);

    /// <summary>Leaves the database at the migration before the last one, with the preservation file in place.</summary>
    public async Task PrepareAsync()
    {
        Directory.CreateDirectory(StoragePath);
        await File.WriteAllTextAsync(Path.Combine(StoragePath, EvidencePreservation.HoldFileName), "test");
        await using var db = Context();
        var all = db.Database.GetMigrations().ToList();
        await db.GetService<IMigrator>().MigrateAsync(all[^2]);
    }
}

public sealed class PreservedMigrationTests
{
    [Fact]
    public async Task A_preserved_database_is_not_upgraded_by_starting_the_application()
    {
        using var f = PendingMigrationFactory.Create(allow: false);
        await f.PrepareAsync();
        try
        {
            var error = Assert.ThrowsAny<Exception>(() => f.CreateClient());
            Assert.Contains("preservation is active", error.ToString());
            await using var db = f.Context();
            Assert.Single(await db.Database.GetPendingMigrationsAsync());
        }
        finally { await using var db = f.Context(); await db.Database.EnsureDeletedAsync(); }
    }

    [Fact]
    public async Task The_schema_upgrade_needs_an_explicit_permission_that_permits_nothing_else()
    {
        using var f = PendingMigrationFactory.Create(allow: true);
        await f.PrepareAsync();
        f.CreateClient();
        await using var db = f.Context();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.True(f.Services.GetRequiredService<EvidencePreservation>().Active);
        Assert.False(f.Services.GetRequiredService<IOptions<RetentionOptions>>().Value.Enabled);
    }
}
