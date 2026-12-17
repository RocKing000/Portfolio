using System.Text.Json;
using Kyc.API.Configuration;
using Kyc.API.Data;
using Kyc.API.Data.Seed;
using Kyc.API.Extensions;
using Kyc.API.Middleware;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

// The product is composed from the registrations in this assembly and nothing else. A hosting-startup assembly named by
// ASPNETCORE_HOSTINGSTARTUPASSEMBLIES can replace any of them after they are made, the closed routing fuse included, so the
// whole mechanism is refused. It is set here, over whatever the environment said, because the builder reads it as it is made.
Environment.SetEnvironmentVariable("ASPNETCORE_PREVENTHOSTINGSTARTUP", "true");

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
    o.UseUtcTimestamp = true;
});

builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 8 * 1024 * 1024);

builder.Services
    .AddKycPlatform(builder.Configuration)
    .AddKycSecurity(builder.Configuration)
    .AddKycApi();

var app = builder.Build();

// Host command, not a server: staff references and second-approval authority. It returns before any migration or seeding.
if (args is ["staff", ..])
{
    Environment.ExitCode = await Kyc.API.Services.Auth.StaffCommand.RunAsync(app.Services, args[1..], Console.Out);
    return;
}

// Database: apply migrations + seed (configurable; on by default for the local MVP).
using (var scope = app.Services.CreateScope())
{
    var dbOptions = scope.ServiceProvider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
    if (dbOptions.ApplyMigrationsOnStartup)
    {
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        // A preserved database is never upgraded as a side effect of starting. A new, empty one may be created.
        var preservation = scope.ServiceProvider.GetRequiredService<Kyc.API.Services.EvidencePreservation>();
        if (preservation.Active && (await db.Database.GetAppliedMigrationsAsync()).Any()
            && (await db.Database.GetPendingMigrationsAsync()).Any()
            && !app.Configuration.GetValue<bool>("Preservation:AllowMigrations"))
            throw new InvalidOperationException(
                "Evidence preservation is active and the database has pending migrations. Back up the database, then start once " +
                "with Preservation__AllowMigrations=true. This permits the schema upgrade only; nothing is deleted.");
        await db.Database.MigrateAsync();
    }
    await scope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
    // Phase 1 stored images in plaintext: encrypt any such file before the API starts serving.
    await scope.ServiceProvider.GetRequiredService<Kyc.API.Services.EvidenceEncryptionMigrator>().RunAsync(CancellationToken.None);
}

app.UseMiddleware<ExceptionHandlingMiddleware>();

// The API description is for developers: it is not served by an installation that is not one.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(o =>
    {
        o.SwaggerEndpoint("/swagger/v1/swagger.json", "E-KYC API v1");
        o.DocumentTitle = "E-KYC API";
    });
}

app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

// Security headers for API responses.
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

app.MapControllers();

// Liveness: process is up. Readiness: database + processing service.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health", new HealthCheckOptions
{
    Predicate = c => c.Tags.Contains("ready"),
    // Degraded (processing service down) still answers 200 so the API is considered up.
    ResultStatusCodes =
    {
        [HealthStatus.Healthy] = StatusCodes.Status200OK,
        [HealthStatus.Degraded] = StatusCodes.Status200OK,
        [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
    },
    ResponseWriter = async (ctx, report) =>
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => new { status = e.Value.Status.ToString(), e.Value.Description }),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    },
});

app.Run();

public partial class Program;
