using System.Text.Json;
using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// A cached catalogue can predate the model that reads it. This reproduces the
/// failure that caused: a version 1 cache had no <c>valueList</c> on enum options,
/// and because that is a positional record parameter it deserialised to null
/// rather than an empty list, so reading a GPO threw a null reference.
///
/// The schema version now forces a rebuild, but the code tolerates it regardless:
/// a stale cache should degrade, not crash.
/// </summary>
public class StaleCatalogTests
{
    /// <summary>A policy as an older Edict would have serialised it.</summary>
    private const string CachedBeforeValueList = """
        {
          "Id": "Test:Old",
          "Name": "Old",
          "Namespace": "Test",
          "DisplayName": "Cached before valueList existed",
          "CategoryPath": "Test",
          "Class": 0,
          "RegistryKey": "SoftwarePoliciesEdict",
          "ValueName": null,
          "Elements": [
            {
              "Id": "Choice",
              "Kind": 5,
              "ValueName": "ChoiceValue",
              "Options": [
                { "DisplayName": "First", "Value": { "Kind": 1, "NumberValue": 1, "IsDelete": false } }
              ]
            }
          ],
          "SourceFile": "Test.admx"
        }
        """;

    private static PolicyDefinition Deserialize() =>
        JsonSerializer.Deserialize<PolicyDefinition>(
            CachedBeforeValueList,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public void An_enum_option_cached_without_its_value_list_is_not_null()
    {
        var policy = Deserialize();

        var option = policy.Elements.Single().Options.Single();

        Assert.NotNull(option.ValueList);
        Assert.Empty(option.ValueList);
    }

    [Fact]
    public void Ownership_can_be_read_from_a_stale_definition()
    {
        // This threw NullReferenceException before the fix, taking down "show me
        // what this GPO does" entirely.
        var ownership = PolicyOwnershipReader.For(Deserialize());

        Assert.Contains(
            ownership.Exact,
            e => e.ValueName == "ChoiceValue");
    }

    [Fact]
    public void A_gpo_can_be_resolved_against_a_stale_catalogue()
    {
        var entries = new[]
        {
            RegistryPolEntry.Dword("SoftwarePoliciesEdict", "ChoiceValue", 1),
        };

        var result = PolicyResolver.Resolve([Deserialize()], entries, PolicyHive.Machine);

        var setting = Assert.Single(result.Settings);
        Assert.Equal("Cached before valueList existed", setting.Policy.DisplayName);
    }

    [Fact]
    public void A_stale_definition_can_still_be_emitted_from()
    {
        var result = PolicyValueEmitter.Emit(
            Deserialize(),
            new PolicySelection("Test:Old", PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?> { ["Choice"] = "0" }));

        Assert.True(result.IsValid, string.Join("; ", result.Problems));
        Assert.Equal(1u, Assert.Single(result.Entries).AsDword());
    }
}
