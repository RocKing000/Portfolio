using System.Diagnostics;
using Kyc.API.Services.Identification;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// Loaded only by a host that is told to by ASPNETCORE_HOSTINGSTARTUPASSEMBLIES, which only the tests below set.
[assembly: HostingStartup(typeof(Kyc.Tests.Integration.UnintendedStartup))]

namespace Kyc.Tests.Integration;

/// <summary>
/// TEST ONLY. An assembly that was never meant to be in a host and tries to open routing: by registering a permissive fuse
/// ("early"), or by changing the registrations after the application has made all of its own ("late"). It notes in a file
/// that it was loaded, and which fuse the built host then holds.
/// </summary>
public sealed class UnintendedStartup : IHostingStartup
{
    public const string AttemptVariable = "KYC_TEST_STARTUP_ATTEMPT", MarkerVariable = "KYC_TEST_STARTUP_MARKER";
    public static readonly List<IDisposable> Hooks = [];

    private static void Open(IServiceCollection s) =>
        s.Replace(ServiceDescriptor.Singleton<IRoutingFuse, OpenRoutingForTests>());

    internal static void Note(string line)
    {
        if (Environment.GetEnvironmentVariable(MarkerVariable) is { Length: > 0 } path) File.AppendAllLines(path, [line]);
    }

    public void Configure(IWebHostBuilder builder)
    {
        Note("loaded");
        var late = Environment.GetEnvironmentVariable(AttemptVariable) == "late";
        if (!late) builder.ConfigureServices(Open);
        Watch(late);
    }

    /// <summary>Waits for the host to be built, notes which fuse it holds and, when late, changes the registrations first.</summary>
    internal static void Watch(bool late) => Hooks.Add(DiagnosticListener.AllListeners.Subscribe(new Listeners(late)));

    private sealed class Listeners(bool late) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>
    {
        public void OnNext(DiagnosticListener listener)
        {
            if (listener.Name == "Microsoft.Extensions.Hosting") Hooks.Add(listener.Subscribe(this));
        }

        public void OnNext(KeyValuePair<string, object?> e)
        {
            if (late && e is { Key: "HostBuilding", Value: IHostBuilder builder }) builder.ConfigureServices((_, s) => Open(s));
            if (e is { Key: "HostBuilt", Value: IHost host }) Note(host.Services.GetRequiredService<IRoutingFuse>().GetType().Name);
        }

        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}

/// <summary>Environment variables are process-wide, so the in-process tests run alone.</summary>
[CollectionDefinition(nameof(HostingStartupTests), DisableParallelization = true)]
public sealed class HostingStartupCollection;

[Collection(nameof(HostingStartupTests))]
public sealed class HostingStartupTests : IDisposable
{
    private const string Assemblies = "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES", Prevent = "ASPNETCORE_PREVENTHOSTINGSTARTUP";
    private readonly Dictionary<string, string?> _before =
        new[] { Assemblies, Prevent, UnintendedStartup.AttemptVariable, UnintendedStartup.MarkerVariable }
            .ToDictionary(n => n, Environment.GetEnvironmentVariable);
    private readonly string _marker = Path.Combine(Path.GetTempPath(), $"kyc-startup-{Guid.NewGuid():N}.txt");

    private string[] Notes => File.Exists(_marker) ? File.ReadAllLines(_marker) : [];

    public void Dispose()
    {
        foreach (var hook in UnintendedStartup.Hooks.ToList()) hook.Dispose();
        UnintendedStartup.Hooks.Clear();
        foreach (var (name, value) in _before) Environment.SetEnvironmentVariable(name, value);
        File.Delete(_marker);
    }

    /// <summary>
    /// The control: a host that does not refuse hosting startup, registering the product's fuse as the product does. It shows
    /// that the loading mechanism works here, and that registering last is not protection enough.
    /// </summary>
    [Fact]
    public async Task Without_the_guard_a_hosting_startup_assembly_can_replace_the_fuse_after_the_application_registers_it()
    {
        Environment.SetEnvironmentVariable(Assemblies, typeof(UnintendedStartup).Assembly.GetName().Name);
        Environment.SetEnvironmentVariable(Prevent, null);
        Environment.SetEnvironmentVariable(UnintendedStartup.AttemptVariable, "late");
        Environment.SetEnvironmentVariable(UnintendedStartup.MarkerVariable, _marker);

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<IRoutingFuse, RoutingFuse>();
        await using var app = builder.Build();

        Assert.IsType<OpenRoutingForTests>(app.Services.GetRequiredService<IRoutingFuse>());
        Assert.Contains("loaded", Notes);
    }

    /// <summary>The product's own entry point in its own process, told to load this assembly and able to find it.</summary>
    [Theory]
    [InlineData("early", null)]
    [InlineData("late", null)]
    [InlineData("late", "false")]
    public async Task The_product_host_loads_no_hosting_startup_assembly(string attempt, string? prevent)
    {
        var environment = new Dictionary<string, string?>
        {
            [Assemblies] = typeof(UnintendedStartup).Assembly.GetName().Name,
            [Prevent] = prevent,
            [UnintendedStartup.AttemptVariable] = attempt,
            [UnintendedStartup.MarkerVariable] = _marker,
        };

        var run = await ProductProcess.StaffAsync(
            ["exec", "--depsfile", "Kyc.Tests.deps.json", "--runtimeconfig", "Kyc.Tests.runtimeconfig.json"], environment);

        // The host was built and the command ran, so an empty note means the assembly was refused, not that nothing started.
        Assert.True(run.Exit == 2, $"exit {run.Exit}: {run.Output} {run.Error}");
        Assert.Contains("staff list", run.Output);
        Assert.Empty(Notes);
    }
}
