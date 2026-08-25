using Edict.Admx.Model;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Binding is where a template becomes settings for a real GPO. A recipe that
/// binds four of its five settings and says nothing is the failure this project
/// exists to prevent.
/// </summary>
public class RecipeBinderTests
{
    private const string PolicyId = "Test.Policies:Timeout";

    private static PolicyDefinition Policy(long? min = null, long? max = null) => new()
    {
        Id = PolicyId,
        Name = "Timeout",
        Namespace = "Test.Policies",
        DisplayName = "Inactivity timeout",
        CategoryPath = "Test",
        Class = PolicyClass.Machine,
        RegistryKey = @"Software\Policies\Edict\Test",
        ValueName = "Configured",
        EnabledList = [],
        DisabledList = [],
        Elements =
        [
            new PolicyElement
            {
                Id = "Seconds",
                Kind = PolicyElementKind.Decimal,
                ValueName = "Seconds",
                MinValue = min,
                MaxValue = max,
            },
        ],
        SourceFile = "Test.admx",
    };

    private static Recipe RecipeWith(
        string template = "{{LockTimeout}}",
        RecipeParameter? parameter = null,
        string policyId = PolicyId) =>
        new(
            Recipe.CurrentSchemaVersion,
            "test",
            "Test recipe",
            null,
            [parameter ?? new RecipeParameter(
                "LockTimeout", "Timeout", null, RecipeParameterType.Number, "900", [], 60, 3600)],
            [new RecipeSetting(
                policyId,
                "Inactivity timeout",
                PolicyState.Enabled,
                PolicyHive.Machine,
                new Dictionary<string, string?> { ["Seconds"] = template })]);

    private static Func<string, PolicyDefinition?> Catalog(PolicyDefinition? policy = null)
    {
        var known = policy ?? Policy();
        return id => id == known.Id ? known : null;
    }

    [Fact]
    public void Substitutes_a_parameter_into_an_element_value()
    {
        var result = RecipeBinder.Bind(
            RecipeWith(),
            new Dictionary<string, string?> { ["LockTimeout"] = "1200" },
            Catalog());

        Assert.True(result.IsValid);

        var (policy, selection) = Assert.Single(result.Staged);

        Assert.Equal(PolicyId, policy.Id);
        Assert.Equal(PolicyState.Enabled, selection.State);
        Assert.Equal("1200", selection.ElementValues["Seconds"]);
    }

    [Fact]
    public void Substitutes_a_parameter_embedded_in_longer_text()
    {
        var recipe = RecipeWith(@"\\{{LockTimeout}}\share");

        var result = RecipeBinder.Bind(
            recipe,
            new Dictionary<string, string?> { ["LockTimeout"] = "600" },
            Catalog(Policy()));

        Assert.Equal(@"\\600\share", Assert.Single(result.Staged).Selection.ElementValues["Seconds"]);
    }

    [Fact]
    public void Uses_the_declared_defaults()
    {
        var recipe = RecipeWith();

        var result = RecipeBinder.Bind(recipe, RecipeBinder.DefaultValues(recipe), Catalog());

        Assert.True(result.IsValid);
        Assert.Equal("900", Assert.Single(result.Staged).Selection.ElementValues["Seconds"]);
    }

    [Fact]
    public void Reports_a_policy_the_catalog_no_longer_holds()
    {
        // Central Stores change. A recipe written against a template that has since
        // been removed must say so rather than apply what is left of itself.
        var result = RecipeBinder.Bind(
            RecipeWith(policyId: "Test.Policies:Gone"),
            new Dictionary<string, string?> { ["LockTimeout"] = "900" },
            Catalog());

        Assert.False(result.IsValid);
        Assert.Empty(result.Staged);

        var missing = Assert.Single(result.Missing);
        Assert.Equal("Test.Policies:Gone", missing.PolicyId);
        Assert.Equal("Inactivity timeout", missing.PolicyName);
    }

    [Fact]
    public void Refuses_a_value_outside_the_parameter_bounds()
    {
        var result = RecipeBinder.Bind(
            RecipeWith(),
            new Dictionary<string, string?> { ["LockTimeout"] = "5" },
            Catalog());

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("below the minimum"));

        // Nothing is staged while a parameter is wrong: a half-substituted setting
        // would look correct in the preview.
        Assert.Empty(result.Staged);
    }

    [Fact]
    public void Refuses_a_value_the_policy_itself_will_not_accept()
    {
        // Inside the recipe's own bounds, outside the ADMX-declared range. Caught
        // here rather than at the preview, where it would read as Edict's fault.
        var result = RecipeBinder.Bind(
            RecipeWith(),
            new Dictionary<string, string?> { ["LockTimeout"] = "3000" },
            Catalog(Policy(min: 60, max: 1800)));

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("Inactivity timeout"));
    }

    [Fact]
    public void Refuses_a_missing_value()
    {
        var result = RecipeBinder.Bind(
            RecipeWith(),
            new Dictionary<string, string?>(),
            Catalog());

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("a value is required"));
    }

    [Fact]
    public void Matches_a_parameter_name_regardless_of_case()
    {
        // Recipe files are hand-edited, so a case mismatch between a declaration
        // and a reference is likely and harmless.
        var result = RecipeBinder.Bind(
            RecipeWith("{{locktimeout}}"),
            new Dictionary<string, string?> { ["LockTimeout"] = "1200" },
            Catalog());

        Assert.True(result.IsValid);
        Assert.Equal("1200", Assert.Single(result.Staged).Selection.ElementValues["Seconds"]);
    }

    [Fact]
    public void Refuses_a_choice_outside_its_choices()
    {
        var parameter = new RecipeParameter(
            "LockTimeout", "Timeout", null, RecipeParameterType.Choice, null, ["600", "900"], null, null);

        var result = RecipeBinder.Bind(
            RecipeWith(parameter: parameter),
            new Dictionary<string, string?> { ["LockTimeout"] = "1200" },
            Catalog());

        Assert.False(result.IsValid);
        Assert.Contains(result.Problems, p => p.Contains("is not one of"));
    }

    [Fact]
    public void Captures_what_is_staged_as_a_recipe()
    {
        var policy = Policy();

        var selection = new PolicySelection(
            policy.Id,
            PolicyState.Enabled,
            PolicyHive.Machine,
            new Dictionary<string, string?> { ["Seconds"] = "900" });

        var recipe = RecipeBinder.Capture("captured", "Captured", "From a change set", [(policy, selection)]);

        Assert.Equal(Recipe.CurrentSchemaVersion, recipe.SchemaVersion);
        Assert.Equal("captured", recipe.Id);

        // Captured values are literal. Deciding which ones vary is the operator's
        // job, and only they can do it.
        Assert.Empty(recipe.Parameters);

        var setting = Assert.Single(recipe.Settings);
        Assert.Equal(policy.Id, setting.PolicyId);
        Assert.Equal("Inactivity timeout", setting.PolicyName);
        Assert.Equal("900", setting.ElementValues["Seconds"]);
    }

    [Fact]
    public void A_captured_recipe_is_valid_when_written_out()
    {
        var policy = Policy();

        var recipe = RecipeBinder.Capture(
            "captured",
            "Captured",
            null,
            [(policy, new PolicySelection(
                policy.Id, PolicyState.Enabled, PolicyHive.Machine,
                new Dictionary<string, string?> { ["Seconds"] = "900" }))]);

        var parsed = RecipeFile.Parse(RecipeFile.Write(recipe));

        Assert.True(parsed.IsValid);
        Assert.Empty(parsed.Problems);
    }
}
