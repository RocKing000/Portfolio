using Kyc.API.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Kyc.Tests.Integration;

/// <summary>
/// Applies the DocumentRouting migration, and its Down, to a database this test creates for itself under a generated name and
/// deletes afterwards. It refuses to run if that name already exists. No other database is opened.
/// </summary>
public sealed class RouteMigrationRollbackTests
{
    private const string Previous = "20261215042008_PortraitExtraction";
    private const string Routing = "20261215151411_DocumentRouting";
    private static readonly string[] NewTables = ["DocumentRouteSelections", "DocumentIdentificationAttempts", "CaptureRequests"];

    private static async Task<bool> TableExistsAsync(KycDbContext db, string table) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables WHERE name = {table}").SingleAsync() == 1;

    private static async Task<bool> ColumnExistsAsync(KycDbContext db, string table, string column) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.columns WHERE object_id = OBJECT_ID({table}) AND name = {column}").SingleAsync() == 1;

    [Fact]
    public async Task The_migration_applies_to_a_fresh_database_rolls_back_cleanly_and_applies_again()
    {
        var name = "EKyc_MigRollback_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<KycDbContext>()
            .UseSqlServer($@"Server={TestSql.Server};Database={name};Trusted_Connection=True;TrustServerCertificate=True").Options;
        await using var db = new KycDbContext(options, TimeProvider.System);
        Assert.False(await db.Database.CanConnectAsync(), "The generated database name already exists; refusing to continue.");
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous);
            foreach (var t in NewTables) Assert.False(await TableExistsAsync(db, t));
            Assert.False(await ColumnExistsAsync(db, "WorkflowVersions", "RoutingMode"));
            var before = await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables").SingleAsync();

            await migrator.MigrateAsync(Routing);
            foreach (var t in NewTables) Assert.True(await TableExistsAsync(db, t));
            foreach (var (table, column) in new[] { ("WorkflowVersions", "RoutingMode"), ("WorkflowVersions", "CompatibilityContract"),
                ("CapturedEvidence", "RouteSelectionId"), ("CapturedEvidence", "IdentificationAttemptId"), ("SessionRequirementProgress", "RouteSelectionId"),
                ("DocumentOcrResults", "RouteSelectionId"), ("DocumentOcrResults", "IdentificationAttemptId") })
                Assert.True(await ColumnExistsAsync(db, table, column), $"{table}.{column}");
            var triggers = await db.Database.SqlQuery<string>($"SELECT name AS [Value] FROM sys.triggers WHERE name LIKE 'TR[_]%AppendOnly'").ToListAsync();
            Assert.Contains("TR_DocumentRouteSelections_AppendOnly", triggers);
            Assert.Contains("TR_DocumentIdentificationAttempts_AppendOnly", triggers);
            Assert.Contains("TR_CaptureRequests_AppendOnly", triggers);

            await migrator.MigrateAsync(Previous);   // the documented rollback: the migration's own Down
            foreach (var t in NewTables) Assert.False(await TableExistsAsync(db, t));
            Assert.False(await ColumnExistsAsync(db, "CapturedEvidence", "RouteSelectionId"));
            Assert.Equal(before, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.tables").SingleAsync());
            Assert.DoesNotContain("TR_CaptureRequests_AppendOnly",
                await db.Database.SqlQuery<string>($"SELECT name AS [Value] FROM sys.triggers").ToListAsync());

            await migrator.MigrateAsync(Routing);    // and forward again
            foreach (var t in NewTables) Assert.True(await TableExistsAsync(db, t));
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
