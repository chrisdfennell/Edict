using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Recipe files are hand-editable, so every way one can be wrong has to produce an
/// explanation rather than a half-applied configuration.
/// </summary>
public class RecipeFileTests
{
    private const string Valid = """
        {
          "schemaVersion": 1,
          "id": "workstation-baseline",
          "name": "Workstation baseline",
          "description": "What every workstation gets.",
          "parameters": [
            {
              "name": "LockTimeout",
              "label": "Screen lock timeout (seconds)",
              "type": "Number",
              "default": "900",
              "minimum": 60,
              "maximum": 3600
            }
          ],
          "settings": [
            {
              "policyId": "InactivityTimeoutSecs",
              "policyName": "Interactive logon: Machine inactivity limit",
              "state": "Enabled",
              "hive": "Machine",
              "elementValues": { "Seconds": "{{LockTimeout}}" }
            }
          ]
        }
        """;

    [Fact]
    public void Reads_a_valid_recipe()
    {
        var result = RecipeFile.Parse(Valid);

        Assert.True(result.IsValid);
        Assert.Empty(result.Problems);

        var recipe = result.Recipe!;

        Assert.Equal("workstation-baseline", recipe.Id);
        Assert.Equal("Workstation baseline", recipe.Name);
        Assert.Equal("What every workstation gets.", recipe.Description);

        var parameter = Assert.Single(recipe.Parameters);
        Assert.Equal("LockTimeout", parameter.Name);
        Assert.Equal(RecipeParameterType.Number, parameter.Type);
        Assert.Equal(60, parameter.Minimum);
        Assert.Equal(3600, parameter.Maximum);

        var setting = Assert.Single(recipe.Settings);
        Assert.Equal(PolicyState.Enabled, setting.State);
        Assert.Equal(PolicyHive.Machine, setting.Hive);
        Assert.Equal("{{LockTimeout}}", setting.ElementValues["Seconds"]);
    }

    [Fact]
    public void Round_trips_through_writing()
    {
        var original = RecipeFile.Parse(Valid).Recipe!;
        var written = RecipeFile.Write(original);
        var again = RecipeFile.Parse(written);

        Assert.True(again.IsValid);

        // Compared as written rather than as records: a record holding lists
        // compares them by reference, so Assert.Equal on the models would pass or
        // fail for reasons that have nothing to do with the round trip.
        Assert.Equal(written, RecipeFile.Write(again.Recipe!));
    }

    [Fact]
    public void Refuses_a_schema_version_it_does_not_understand()
    {
        // Guessing at a later build's meaning for the same fields is how a recipe
        // silently configures something other than what it says.
        var result = RecipeFile.Parse(Valid.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("schema version 2"));
    }

    [Fact]
    public void Explains_malformed_json_rather_than_throwing()
    {
        var result = RecipeFile.Parse("{ this is not json");

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("not valid JSON"));
    }

    [Fact]
    public void Rejects_a_placeholder_with_no_matching_parameter()
    {
        var result = RecipeFile.Parse(Valid.Replace("{{LockTimeout}}", "{{Timeout}}"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("'Timeout'") && p.Contains("does not declare"));
    }

    [Fact]
    public void Rejects_an_unclosed_placeholder()
    {
        var result = RecipeFile.Parse(Valid.Replace("{{LockTimeout}}", "{{LockTimeout"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("unclosed"));
    }

    [Fact]
    public void Warns_about_a_parameter_nothing_uses()
    {
        // Not an error: a parameter may be left behind while a recipe is edited.
        var result = RecipeFile.Parse(Valid.Replace("\"{{LockTimeout}}\"", "\"900\""));

        Assert.True(result.IsValid);
        Assert.Contains(result.Warnings, w => w.Contains("LockTimeout") && w.Contains("nothing uses it"));
    }

    [Fact]
    public void Rejects_a_default_outside_its_own_bounds()
    {
        var result = RecipeFile.Parse(Valid.Replace("\"default\": \"900\"", "\"default\": \"10\""));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("below the minimum"));
    }

    [Fact]
    public void Rejects_a_minimum_above_its_maximum()
    {
        var result = RecipeFile.Parse(Valid.Replace("\"minimum\": 60", "\"minimum\": 9000"));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("minimum"));
    }

    [Fact]
    public void Rejects_a_duplicate_parameter_name()
    {
        var result = RecipeFile.Parse("""
            {
              "schemaVersion": 1, "id": "dupe", "name": "Duplicate",
              "parameters": [
                { "name": "Timeout", "type": "Text" },
                { "name": "Timeout", "type": "Number" }
              ],
              "settings": [
                { "policyId": "P", "state": "Enabled", "hive": "Machine",
                  "elementValues": { "E": "{{Timeout}}" } }
              ]
            }
            """);

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("more than once"));
    }

    [Fact]
    public void Rejects_the_same_policy_twice_in_one_hive()
    {
        // The second would silently win, which is not something a template should
        // ever do quietly.
        var result = RecipeFile.Parse("""
            {
              "schemaVersion": 1, "id": "twice", "name": "Twice",
              "settings": [
                { "policyId": "P", "state": "Enabled", "hive": "Machine" },
                { "policyId": "P", "state": "Disabled", "hive": "Machine" }
              ]
            }
            """);

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("more than once"));
    }

    [Fact]
    public void Allows_the_same_policy_in_both_hives()
    {
        // A policy that exists on both sides is genuinely two settings.
        var result = RecipeFile.Parse("""
            {
              "schemaVersion": 1, "id": "both", "name": "Both",
              "settings": [
                { "policyId": "P", "state": "Enabled", "hive": "Machine" },
                { "policyId": "P", "state": "Disabled", "hive": "User" }
              ]
            }
            """);

        Assert.True(result.IsValid);
        Assert.Equal(2, result.Recipe!.Settings.Count);
    }

    [Fact]
    public void Rejects_a_recipe_with_no_settings()
    {
        var result = RecipeFile.Parse("""
            { "schemaVersion": 1, "id": "empty", "name": "Empty", "settings": [] }
            """);

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("would do nothing"));
    }

    [Fact]
    public void Rejects_an_unknown_state_or_hive()
    {
        var state = RecipeFile.Parse(Valid.Replace("\"state\": \"Enabled\"", "\"state\": \"Sideways\""));
        var hive = RecipeFile.Parse(Valid.Replace("\"hive\": \"Machine\"", "\"hive\": \"Elsewhere\""));

        Assert.False(state.IsValid);
        Assert.False(hive.IsValid);
    }

    [Theory]
    [InlineData("workstation-baseline", true)]
    [InlineData("Baseline_2", true)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("has space", false)]
    [InlineData("../escape", false)]
    [InlineData("-leading-hyphen", false)]
    [InlineData("CON.json", false)]
    public void Only_accepts_an_id_that_is_safe_as_a_file_name(string id, bool expected)
    {
        // The id becomes the file name, so anything that could climb out of the
        // recipe folder has to be refused here.
        Assert.Equal(expected, RecipeFile.IsValidId(id));
    }
}
