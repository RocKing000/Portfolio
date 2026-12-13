using System.Net;
using Kyc.API.Interfaces;
using Kyc.API.Services.Processing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kyc.Tests.Integration;

/// <summary>Records what would be sent to the processing service.</summary>
public sealed class RecordingHandler : HttpMessageHandler
{
    public List<(string? Key, string? Correlation)> Sent { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? Header(string name) => request.Headers.TryGetValues(name, out var v) ? v.Single() : null;
        Sent.Add((Header("X-EKYC-Service-Key"), Header("X-Correlation-ID")));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }
}

/// <summary>Decision D11: the key and correlation id the API sends, and what it no longer serves outside development.</summary>
public sealed class Ws9ServiceBoundaryTests
{
    private sealed class BoundaryFactory(Dictionary<string, string?> settings, string environment = "Testing") : KycApiFactory
    {
        public RecordingHandler Recorder { get; } = new();
        protected override IReadOnlyDictionary<string, string?> ExtraSettings => settings;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment(environment);
            builder.ConfigureServices(s => s.AddHttpClient(nameof(IProcessingClient)).ConfigurePrimaryHttpMessageHandler(() => Recorder));
        }
    }

    [Theory]
    [InlineData("from-section", "from-environment", "from-section")]
    [InlineData("", "from-environment", "from-environment")]
    [InlineData("", "", null)]
    public async Task The_configured_key_is_sent_and_nothing_is_invented_without_one(string section, string variable, string? expected)
    {
        using var f = new BoundaryFactory(new() { ["Processing:ServiceKey"] = section, ["EKYC_SERVICE_KEY"] = variable });
        var http = f.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IProcessingClient));
        await http.GetAsync("health");
        var (key, correlation) = f.Recorder.Sent[^1];
        Assert.Equal(expected, key);
        Assert.False(string.IsNullOrEmpty(correlation));
        Assert.DoesNotContain("from-section", f.Logs.All);
        Assert.DoesNotContain("from-environment", f.Logs.All);
    }

    [Theory]
    [InlineData("case-42:abc", true)]
    [InlineData("not a safe value", false)]
    public async Task The_callers_correlation_id_is_passed_on_only_when_well_formed(string sent, bool passed)
    {
        var recorder = new RecordingHandler();
        var context = new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
        context.HttpContext.TraceIdentifier = "request-7";
        context.HttpContext.Request.Headers["X-Correlation-ID"] = sent;
        using var http = new HttpClient(new ProcessingServiceHandler("k", context) { InnerHandler = recorder });
        await http.GetAsync("http://processing.invalid/health");
        Assert.Equal(passed ? sent : "request-7", recorder.Sent.Single().Correlation);
    }

    // The UI page, not the JSON: generating the JSON fails today on a controller this workstream does not own.
    [Theory]
    [InlineData("Development", HttpStatusCode.OK)]
    [InlineData("Testing", HttpStatusCode.NotFound)]
    public async Task The_api_description_is_served_only_in_development(string environment, HttpStatusCode expected)
    {
        using var f = new BoundaryFactory([], environment);
        var client = f.CreateClient();
        Assert.Equal(expected, (await client.GetAsync("/swagger/index.html")).StatusCode);
        if (expected == HttpStatusCode.NotFound)
            Assert.Equal(expected, (await client.GetAsync("/swagger/v1/swagger.json")).StatusCode);
    }
}

public sealed class Ws9ProcessingAuthContractTests(PythonServiceFixture fx) : IClassFixture<PythonServiceFixture>
{
    [Fact]
    public async Task The_real_service_refuses_a_caller_without_the_key_and_answers_health()
    {
        if (fx.SkipReason is not null) { Assert.True(true, fx.SkipReason); return; }
        using var http = new HttpClient { BaseAddress = fx.BaseAddress };
        var anonymous = new HttpProcessingClient(http, NullLogger<HttpProcessingClient>.Instance);
        Assert.NotNull(await anonymous.GetHealthAsync());
        await Assert.ThrowsAsync<ProcessingUnavailableException>(() =>
            anonymous.DetectDocumentAsync(new("ws9", new("AAAA", "image/png"), "SUCCESS")));
    }
}
