using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Models;
using Kyc.API.Services.Identification;
using Kyc.API.Services.Workflow;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>Opt-in: needs Node and the frontend's installed packages. Reported as skipped otherwise, never as passed.</summary>
public sealed class UiJourneyFactAttribute : FactAttribute
{
    public UiJourneyFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EKYC_RUN_UI_JOURNEY") != "1") Skip = "Set EKYC_RUN_UI_JOURNEY=1 to run the Angular journey.";
    }
}

/// <summary>
/// SCRIPTED ORCHESTRATION TEST. Serves the API on a loopback port with a disposable database and runs the Angular journey spec
/// against it, with real authentication. Identification is scripted and processing is the test double. Synthetic bytes only.
/// </summary>
[Collection("RoutedWorkflow")]
public sealed class AngularJourneyTests
{
    private const string Origin = "http://localhost:3000"; // the page address of the frontend's test environment

    [UiJourneyFact]
    public async Task The_angular_store_completes_aadhaar_pan_and_passport_capture_against_the_backend()
    {
        // Read while the host is being built, so it has to come from the environment. This process only.
        Environment.SetEnvironmentVariable("Cors__AllowedOrigins__0", Origin);
        await using var factory = new RoutedFactory();
        factory.UseKestrel(0);
        factory.StartServer();
        var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()
            .Replace("[::]", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1");

        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("UI_ROUTED", "Routed UI journey", "t"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();

        var images = new Dictionary<string, byte>
        {
            ["aadhaarFront"] = AadhaarFront, ["aadhaarBack"] = AadhaarBack, ["panFront"] = PanFront, ["passportInfo"] = PassportInfo,
            ["passportAddress"] = PassportAddress, ["unsure"] = Unsure, ["down"] = Down,
        };
        var app = Path.Combine(RepositoryRoot(), "frontend", "angular-app");
        // The frontend test runner finds no tests when the drive letter of its directory is lower case.
        app = char.ToUpperInvariant(app[0]) + app[1..];
        var start = new ProcessStartInfo("cmd.exe", "/c npx ng test --watch=false --include=src/app/journey/identity-journey.live.spec.ts")
        {
            WorkingDirectory = app, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        start.Environment["EKYC_JOURNEY_URL"] = address.TrimEnd('/');
        start.Environment["EKYC_JOURNEY_IMAGES"] = JsonSerializer.Serialize(images.ToDictionary(x => x.Key, x => Convert.ToBase64String(Image(x.Value))));

        using var run = Process.Start(start)!;
        var output = run.StandardOutput.ReadToEndAsync();
        var errors = run.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await run.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { run.Kill(entireProcessTree: true); throw; }
        var log = await output + await errors;
        Assert.True(run.ExitCode == 0, log);
        Assert.Matches(@"Tests\s+.*3 passed", System.Text.RegularExpressions.Regex.Replace(log, @"\x1B\[[0-9;]*m", ""));

        // What the backend holds afterwards: one route per journey, every page effective, nothing approved.
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        var selections = await db.RouteSelections.AsNoTracking().ToListAsync();
        Assert.Equal(["AADHAAR", "PAN", "PASSPORT"], selections.Select(s => s.DocumentType).Order());
        var gate = scope.ServiceProvider.GetRequiredService<AutomatedApprovalGate>();
        foreach (var selection in selections)
        {
            var route = await EffectiveRoute.LoadAsync(db, selection.KycSessionId, selection.RequirementKey, default);
            Assert.True(route.Complete, selection.DocumentType);
            var session = await db.KycSessions.AsNoTracking().SingleAsync(s => s.Id == selection.KycSessionId);
            Assert.NotEqual(SessionStatus.COMPLETED, session.Status);
            Assert.NotEmpty(await gate.BlockersAsync(selection.KycSessionId, default));
        }
    }

    private static string RepositoryRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "frontend", "angular-app"))) return d.FullName;
        throw new DirectoryNotFoundException("The frontend was not found above the test binaries.");
    }
}
