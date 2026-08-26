using Edict.GroupPolicy;
using Edict.Policy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// The recipes that ship with Edict are seeded into the operator's repository the
/// first time it is created, so a broken one arrives looking like their problem.
/// </summary>
public class ShippedRecipeTests
{
    public static TheoryData<string, string> Shipped()
    {
        var data = new TheoryData<string, string>();

        foreach (var (name, json) in RecipeStore.ShippedRecipes())
        {
            data.Add(name, json);
        }

        return data;
    }

    [Fact]
    public void There_are_recipes_to_ship()
    {
        // Guards the embedding itself: a csproj glob that stopped matching would
        // otherwise make every test below vacuously pass.
        Assert.NotEmpty(RecipeStore.ShippedRecipes());
    }

    [Theory]
    [MemberData(nameof(Shipped))]
    public void Parses_without_problems(string name, string json)
    {
        var parsed = RecipeFile.Parse(json);

        Assert.True(
            parsed.IsValid,
            $"{name} did not parse: {string.Join("; ", parsed.Problems)}");
    }

    [Theory]
    [MemberData(nameof(Shipped))]
    public void Has_no_warnings(string name, string json)
    {
        // A parameter nothing uses is tolerated in an operator's own recipe; in one
        // we ship it is just a mistake.
        var parsed = RecipeFile.Parse(json);

        Assert.True(
            parsed.Warnings.Count == 0,
            $"{name}: {string.Join("; ", parsed.Warnings)}");
    }

    [Theory]
    [MemberData(nameof(Shipped))]
    public void Is_named_for_its_id(string name, string json)
    {
        // The store rejects a file whose name disagrees with its id, so a shipped
        // recipe that got this wrong would appear as broken rather than usable.
        var recipe = RecipeFile.Parse(json).Recipe!;

        Assert.EndsWith($".{recipe.Id}.json", name, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Shipped))]
    public void Explains_itself(string name, string json)
    {
        var recipe = RecipeFile.Parse(json).Recipe!;

        Assert.False(
            string.IsNullOrWhiteSpace(recipe.Description),
            $"{name} has no description, so the recipe list would not say what it does.");

        foreach (var parameter in recipe.Parameters)
        {
            Assert.False(
                string.IsNullOrWhiteSpace(parameter.Help),
                $"{name}: parameter '{parameter.Name}' has no help text.");
        }
    }

    [Theory]
    [MemberData(nameof(Shipped))]
    public void Every_parameter_has_a_usable_default(string name, string json)
    {
        // A shipped recipe should be applyable without editing anything, so every
        // parameter needs a default that is legal for it.
        var recipe = RecipeFile.Parse(json).Recipe!;

        foreach (var parameter in recipe.Parameters)
        {
            Assert.False(
                string.IsNullOrWhiteSpace(parameter.Default),
                $"{name}: parameter '{parameter.Name}' has no default.");

            Assert.Null(RecipeTemplate.ValidateValue(parameter, parameter.Default));
        }
    }

    [Fact]
    public async Task Are_installed_into_a_new_repository_and_not_reinstalled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"edict-seed-test-{Guid.NewGuid():N}");

        try
        {
            RecipeStore Store() => new(
                Options.Create(new RecipeStoreOptions { RepositoryPath = path }),
                NullLogger<RecipeStore>.Instance,
                TimeProvider.System);

            var seeded = await Store().ListAsync();

            Assert.Equal(RecipeStore.ShippedRecipes().Count(), seeded.Recipes.Count);
            Assert.Empty(seeded.Broken);

            // Deleting one must stick. Re-seeding on every start would resurrect a
            // recipe the operator deliberately removed.
            var first = seeded.Recipes[0].Recipe.Id;
            await Store().DeleteAsync(first, "CONTOSO\\admin");

            var after = await Store().ListAsync();

            Assert.DoesNotContain(after.Recipes, r => r.Recipe.Id == first);
            Assert.Equal(seeded.Recipes.Count - 1, after.Recipes.Count);
        }
        finally
        {
            try
            {
                if (Directory.Exists(path))
                {
                    foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }

                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Ids_are_unique()
    {
        var ids = RecipeStore.ShippedRecipes()
            .Select(r => RecipeFile.Parse(r.Json).Recipe!.Id)
            .ToList();

        // Two with the same id would silently overwrite each other when seeded.
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Every_policy_they_reference_is_named()
    {
        // The policy name is what the operator is shown when the catalog does not
        // hold the policy. Without it they get an opaque identifier.
        foreach (var (name, json) in RecipeStore.ShippedRecipes())
        {
            foreach (var setting in RecipeFile.Parse(json).Recipe!.Settings)
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(setting.PolicyName),
                    $"{name}: '{setting.PolicyId}' has no policyName.");
            }
        }
    }
}
