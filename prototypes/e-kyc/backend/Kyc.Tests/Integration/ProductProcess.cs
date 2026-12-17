using System.Diagnostics;

namespace Kyc.Tests.Integration;

/// <summary>
/// The product's own entry point in its own process. "staff" alone builds the whole host, prints its usage and leaves: no
/// database is opened and nothing is served.
/// </summary>
internal static class ProductProcess
{
    public static async Task<(int Exit, string Output, string Error)> StaffAsync(
        IEnumerable<string> host, IReadOnlyDictionary<string, string?> environment)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in host.Append("Kyc.API.dll").Append("staff")) start.ArgumentList.Add(argument);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["Jwt__SigningKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
        // Never opened; named so that no configured database could be, whatever the command came to do.
        start.Environment["ConnectionStrings__KycDatabase"] =
            $"Server={TestSql.Server};Database=Kyc_NeverCreated;Trusted_Connection=True;TrustServerCertificate=True";
        foreach (var (name, value) in environment)
        {
            if (value is null) start.Environment.Remove(name);
            else start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(limit.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        return (process.ExitCode, await output, await error);
    }
}
