using System.Text.Json;
using System.Text.Json.Serialization;
using Kyc.API.Contracts.V1;

namespace Kyc.Tests;

/// <summary>The generated C# contracts accept the shared fixtures and carry the values of the catalogue.</summary>
public class Ws10ContractTests
{
    private static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static JsonElement Shared(string file)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "shared", "contracts", file))) folder = folder.Parent;
        Assert.NotNull(folder);
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(folder.FullName, "shared", "contracts", file))).RootElement;
    }

    [Fact]
    public void Every_fixture_round_trips_through_its_record()
    {
        var records = Shared("fixtures.json").GetProperty("records");
        var names = Shared("catalogue.json").GetProperty("records").EnumerateObject().Select(p => p.Name).ToList();
        foreach (var name in names)
        {
            var type = typeof(ContractInfo).Assembly.GetType($"Kyc.API.Contracts.V1.{name}", throwOnError: true)!;
            var fixture = records.GetProperty(name);
            var value = fixture.Deserialize(type, Strict);
            var written = JsonSerializer.SerializeToElement(value, type, Strict);
            var present = written.EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name);
            Assert.Equal(fixture.EnumerateObject().Select(p => p.Name).Order(), present.Order());
        }
    }

    [Fact]
    public void Enums_and_version_match_the_catalogue()
    {
        var catalogue = Shared("catalogue.json");
        Assert.Equal(catalogue.GetProperty("contractVersion").GetString(), ContractInfo.Version);
        foreach (var definition in catalogue.GetProperty("enums").EnumerateObject())
        {
            var type = typeof(ContractInfo).Assembly.GetType($"Kyc.API.Contracts.V1.{definition.Name}", throwOnError: true)!;
            Assert.Equal(definition.Value.EnumerateArray().Select(v => v.GetString()!), Enum.GetNames(type));
        }
    }
}
