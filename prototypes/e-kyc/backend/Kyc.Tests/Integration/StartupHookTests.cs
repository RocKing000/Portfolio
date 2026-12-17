using System.Text.Json.Nodes;

namespace Kyc.Tests.Integration;

/// <summary>
/// A .NET startup hook runs before Program.cs, so the product cannot refuse one in code. It is refused by the runtime
/// configuration the build writes beside the product (StartupHookSupport in Kyc.API.csproj). These tests run the product's
/// entry point with that configuration, and with a controlled hook (StartupHook.cs) that the environment names.
/// </summary>
public sealed class StartupHookTests : IDisposable
{
    private const string Hooks = "DOTNET_STARTUP_HOOKS", Setting = "System.StartupHookProvider.IsSupported";
    private readonly string _marker = Path.Combine(Path.GetTempPath(), $"kyc-hook-{Guid.NewGuid():N}.txt");
    private readonly string _altered = Path.Combine(Path.GetTempPath(), $"kyc-hook-{Guid.NewGuid():N}.runtimeconfig.json");

    private string[] Notes => File.Exists(_marker) ? File.ReadAllLines(_marker) : [];
    private static string Beside(string file) => Path.Combine(AppContext.BaseDirectory, file);
    private static string Fixture => typeof(StartupHookTests).Assembly.Location;

    public void Dispose()
    {
        File.Delete(_marker);
        File.Delete(_altered);
    }

    private static JsonNode? SettingIn(string file) =>
        JsonNode.Parse(File.ReadAllText(Beside(file)))!["runtimeOptions"]!["configProperties"]?[Setting];

    [Fact]
    public void The_product_is_built_with_startup_hooks_off_and_the_test_host_is_not()
    {
        Assert.False(SettingIn("Kyc.API.runtimeconfig.json")?.GetValue<bool>() ?? true);
        Assert.Null(SettingIn("Kyc.Tests.runtimeconfig.json"));
    }

    /// <summary>
    /// The control, and a limit of the protection: whoever can change the file beside the product can turn hooks back on, and
    /// the hook then runs first and replaces the fuse. It also shows that the fixture works, so its silence elsewhere means
    /// something.
    /// </summary>
    [Fact]
    public async Task With_the_runtime_configuration_altered_the_hook_runs_and_replaces_the_fuse()
    {
        var config = JsonNode.Parse(File.ReadAllText(Beside("Kyc.API.runtimeconfig.json")))!;
        config["runtimeOptions"]!["configProperties"]![Setting] = true;
        File.WriteAllText(_altered, config.ToJsonString());

        var run = await RunAsync(["exec", "--runtimeconfig", _altered], Fixture);

        Assert.True(run.Exit == 2, $"exit {run.Exit}: {run.Output} {run.Error}");
        Assert.Contains("hook ran", Notes);
        Assert.Contains(nameof(OpenRoutingForTests), Notes);
    }

    /// <summary>The second value of each case is an environment variable someone might hope would turn hooks back on.</summary>
    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, null)]
    [InlineData(false, Setting, "true")]
    [InlineData(false, "DOTNET_" + Setting, "true")]
    [InlineData(false, "DOTNET_StartupHookSupport", "true")]
    [InlineData(false, "StartupHookSupport", "true")]
    public async Task The_product_as_built_runs_no_startup_hook(bool bySimpleName, string? variable, string? value)
    {
        var hook = bySimpleName ? Path.GetFileNameWithoutExtension(Fixture) : Fixture;
        var extra = variable is null ? [] : new Dictionary<string, string?> { [variable] = value };

        var run = await RunAsync([], hook, extra);

        // The host was built and the command ran, so an empty note means the hook was not run, not that nothing started.
        Assert.True(run.Exit == 2, $"exit {run.Exit}: {run.Output} {run.Error}");
        Assert.Contains("staff list", run.Output);
        Assert.Empty(Notes);
    }

    private Task<(int Exit, string Output, string Error)> RunAsync(
        string[] host, string hook, Dictionary<string, string?>? extra = null) =>
        ProductProcess.StaffAsync(host, new Dictionary<string, string?>(extra ?? [])
        {
            [Hooks] = hook,
            [UnintendedStartup.MarkerVariable] = _marker,
        });
}
