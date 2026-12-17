using System.Net.Http.Json;
using System.Text.Json;
using Kyc.API.Data;
using Kyc.API.DTOs;
using Kyc.API.Services.Identification;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Kyc.Tests.ScriptedIdentification;

namespace Kyc.Tests.Integration;

/// <summary>
/// The product's routing fuse, registered as the product registers it, in a host of each environment. The environment is changed
/// after the host is built from the test settings, so that only the name differs. Disposable databases, synthetic bytes only.
/// </summary>
[Collection("RoutedWorkflow")]
public sealed class RoutingFuseTests
{
    internal sealed class HostFactory(string environment, Dictionary<string, string?>? settings = null) : KycApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> ExtraSettings => settings ?? [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment(environment);
        }
    }

    private static async Task<HttpClient> PublishRoutedAsync(KycApiFactory factory)
    {
        var admin = await factory.LoginAsync("admin", KycApiFactory.AdminPassword);
        var draft = await (await admin.PostAsJsonAsync("/api/workflows", new CreateWorkflowRequest("FUSE_ROUTED", "Fuse", "t"))).ReadAsync<WorkflowVersionDto>();
        (await admin.PutAsJsonAsync($"/api/workflows/{draft.Id}/routing", new SetRoutingRequest("IDENTIFY_AND_ROUTE", "one-identity-document/2"), ApiHelpers.Json)).EnsureSuccessStatusCode();
        var published = await (await admin.PostAsJsonAsync($"/api/workflows/{draft.Id}/publish", new PublishRequest(null))).ReadAsync<WorkflowVersionDto>();
        (await admin.PostAsync($"/api/workflows/definitions/{published.WorkflowDefinitionId}/default", null)).EnsureSuccessStatusCode();
        return admin;
    }

    internal static async Task AssertClosedAsync(KycApiFactory factory, string environment)
    {
        using (var scope = factory.Services.CreateScope())
        {
            Assert.Equal(environment, scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Hosting.IWebHostEnvironment>().EnvironmentName);
            Assert.IsType<RoutingFuse>(scope.ServiceProvider.GetRequiredService<IRoutingFuse>());
        }
        await PublishRoutedAsync(factory);
        var response = await factory.CreateClient().PostAsync("/api/kyc/sessions", null);

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("ROUTING_CLOSED", body);
        Assert.Contains("LIVE_ROUTING_NOT_APPROVED", body);
        using var after = factory.Services.CreateScope();
        Assert.False(await after.ServiceProvider.GetRequiredService<KycDbContext>().KycSessions.AnyAsync());
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Production")]
    public async Task No_environment_opens_a_routed_session(string environment)
    {
        using var factory = new HostFactory(environment);
        await AssertClosedAsync(factory, environment);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("not-a-boolean")]
    [InlineData("")]
    public async Task No_setting_missing_or_malformed_opens_a_routed_session(string value)
    {
        // No such setting exists. These are the names somebody might try.
        using var factory = new HostFactory("Development", new()
        {
            ["LiveRoutingApproved"] = value, ["Routing:LiveRoutingApproved"] = value, ["RoutingFuse:LiveRoutingApproved"] = value,
        });
        await AssertClosedAsync(factory, "Development");
    }

    [Fact]
    public async Task A_production_host_with_those_settings_stays_closed_beside_a_test_host_that_is_open()
    {
        // The replacement lives in one test host's own container; building it changes nothing for any other host.
        using var open = new RoutedFactory();
        using (var scope = open.Services.CreateScope())
            Assert.IsType<OpenRoutingForTests>(scope.ServiceProvider.GetRequiredService<IRoutingFuse>());

        using var factory = new HostFactory("Production", new()
        {
            ["LiveRoutingApproved"] = "true", ["Routing:LiveRoutingApproved"] = "true",
            ["IRoutingFuse"] = typeof(OpenRoutingForTests).AssemblyQualifiedName,
            ["RoutingFuse:Type"] = typeof(OpenRoutingForTests).AssemblyQualifiedName,
        });
        await AssertClosedAsync(factory, "Production");
    }

    [Fact]
    public void The_product_does_not_reference_the_assembly_that_holds_the_test_replacement()
    {
        var product = typeof(RoutingFuse).Assembly;

        Assert.NotEqual(product, typeof(OpenRoutingForTests).Assembly);
        Assert.DoesNotContain(product.GetReferencedAssemblies(), a => a.Name == typeof(OpenRoutingForTests).Assembly.GetName().Name);
        Assert.Null(product.GetType(typeof(OpenRoutingForTests).FullName!));
    }

    [Fact]
    public async Task A_session_opened_earlier_identifies_no_page_once_the_fuse_is_closed()
    {
        using var open = new RoutedFactory();
        var admin = await PublishRoutedAsync(open);
        var (state, client) = await open.NewSessionAsync();
        (await client.PostAsJsonAsync($"/api/kyc/sessions/{state.Id}/start", new { })).EnsureSuccessStatusCode();

        // The same database and session, now served by the product's fuse.
        using var shut = open.WithWebHostBuilder(b => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(b,
            s => s.AddSingleton<IRoutingFuse, RoutingFuse>()));
        var later = shut.CreateClient();
        later.DefaultRequestHeaders.Add("X-KYC-Session-Token", client.DefaultRequestHeaders.GetValues("X-KYC-Session-Token").Single());
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Image(PanFront));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "p.jpg");
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/kyc/sessions/{state.Id}/identity-document/primary") { Content = form };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var response = await later.SendAsync(request);

        Assert.Contains("ROUTING_CLOSED", await response.Content.ReadAsStringAsync());
        using var scope = open.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KycDbContext>();
        Assert.False(await db.IdentificationAttempts.AnyAsync(a => a.KycSessionId == state.Id));
        Assert.False(await db.CapturedEvidence.AnyAsync(e => e.KycSessionId == state.Id));
    }

    [Fact]
    public void The_product_holds_one_fuse_and_its_approval_is_off()
    {
        var fuses = typeof(RoutingFuse).Assembly.GetTypes().Where(t => typeof(IRoutingFuse).IsAssignableFrom(t) && !t.IsInterface);

        Assert.Equal([typeof(RoutingFuse)], fuses);
        var approval = typeof(RoutingFuse).GetField(nameof(RoutingFuse.LiveRoutingApproved))!;
        Assert.True(approval.IsLiteral); // a compile-time constant: nothing at run time can set it
        Assert.Equal(false, approval.GetRawConstantValue());
    }
}
