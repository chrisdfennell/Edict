using Edict.GroupPolicy;
using Edict.Policy;
using LibGit2Sharp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// Against a real git repository, because "every edit is recoverable" is the whole
/// reason recipes live in one.
/// </summary>
public sealed class RecipeStoreTests : IDisposable
{
    private readonly string _repositoryPath = Path.Combine(
        Path.GetTempPath(), $"edict-recipes-test-{Guid.NewGuid():N}");

    private readonly RecipeStore _store;

    public RecipeStoreTests() =>
        _store = new RecipeStore(
            // Seeding off: these tests are about the store's behaviour, and the
            // recipes that ship with Edict have their own tests.
            Options.Create(new RecipeStoreOptions
            {
                RepositoryPath = _repositoryPath,
                SeedShippedRecipes = false,
            }),
            NullLogger<RecipeStore>.Instance,
            TimeProvider.System);

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(_repositoryPath))
            {
                return;
            }

            // Git marks objects read-only, which blocks a plain recursive delete.
            foreach (var file in Directory.EnumerateFiles(_repositoryPath, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_repositoryPath, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Recipe Sample(string id = "baseline", string name = "Baseline") =>
        new(
            Recipe.CurrentSchemaVersion,
            id,
            name,
            "A sample.",
            [],
            [new RecipeSetting(
                "Test.Policies:Sample",
                "A sample setting",
                PolicyState.Enabled,
                PolicyHive.Machine,
                new Dictionary<string, string?>())]);

    private void WriteRaw(string fileName, string contents)
    {
        Directory.CreateDirectory(_repositoryPath);
        File.WriteAllText(Path.Combine(_repositoryPath, fileName), contents);
    }

    [Fact]
    public async Task Saves_and_reads_back_a_recipe()
    {
        await _store.SaveAsync(Sample(), "CONTOSO\\admin");

        var stored = await _store.GetAsync("baseline");

        Assert.NotNull(stored);
        Assert.Equal("Baseline", stored.Recipe.Name);
        Assert.Equal("baseline.json", stored.FileName);
    }

    [Fact]
    public async Task Commits_every_save()
    {
        var first = await _store.SaveAsync(Sample(), "CONTOSO\\admin");
        var second = await _store.SaveAsync(Sample(name: "Renamed"), "CONTOSO\\admin");

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);

        using var repository = new Repository(_repositoryPath);
        var messages = repository.Commits.Select(c => c.Message.Trim()).ToList();

        Assert.Contains("Add recipe 'Baseline'", messages);
        Assert.Contains("Update recipe 'Renamed'", messages);
    }

    [Fact]
    public async Task Records_the_operator_as_the_author()
    {
        // Edict never impersonates, so the account it runs as is the person who
        // made the change.
        await _store.SaveAsync(Sample(), "CONTOSO\\admin");

        using var repository = new Repository(_repositoryPath);

        Assert.Equal("CONTOSO\\admin", repository.Commits.First().Author.Name);
    }

    [Fact]
    public async Task Saving_an_unchanged_recipe_commits_nothing()
    {
        await _store.SaveAsync(Sample(), "CONTOSO\\admin");
        var again = await _store.SaveAsync(Sample(), "CONTOSO\\admin");

        Assert.Null(again);
    }

    [Fact]
    public async Task Deletes_a_recipe_but_keeps_it_in_history()
    {
        await _store.SaveAsync(Sample(), "CONTOSO\\admin");
        var commit = await _store.DeleteAsync("baseline", "CONTOSO\\admin");

        Assert.NotNull(commit);
        Assert.Null(await _store.GetAsync("baseline"));

        // The file is gone; the repository still has it. That is the point.
        using var repository = new Repository(_repositoryPath);
        Assert.Contains("Delete recipe 'baseline'", repository.Commits.Select(c => c.Message.Trim()));
    }

    [Fact]
    public async Task Deleting_something_that_is_not_there_does_nothing()
    {
        Assert.Null(await _store.DeleteAsync("never-existed", "CONTOSO\\admin"));
    }

    [Fact]
    public async Task Lists_recipes_by_name()
    {
        await _store.SaveAsync(Sample("zulu", "Zulu"), "CONTOSO\\admin");
        await _store.SaveAsync(Sample("alpha", "Alpha"), "CONTOSO\\admin");

        var catalog = await _store.ListAsync();

        Assert.Equal(["Alpha", "Zulu"], catalog.Recipes.Select(r => r.Recipe.Name));
        Assert.Empty(catalog.Broken);
    }

    [Fact]
    public async Task Reports_a_file_that_will_not_parse_rather_than_hiding_it()
    {
        await _store.SaveAsync(Sample(), "CONTOSO\\admin");
        WriteRaw("broken.json", "{ not json at all");

        var catalog = await _store.ListAsync();

        // A recipe that has quietly vanished from the list because of a typo is a
        // support call. The good one is still listed.
        Assert.Equal("Baseline", Assert.Single(catalog.Recipes).Recipe.Name);

        var broken = Assert.Single(catalog.Broken);
        Assert.Equal("broken.json", broken.FileName);
        Assert.Contains(broken.Problems, p => p.Contains("not valid JSON"));
    }

    [Fact]
    public async Task Reports_a_recipe_whose_id_disagrees_with_its_file_name()
    {
        // Otherwise it would be fetched under one name and saved under another.
        WriteRaw("named-one-thing.json", RecipeFile.Write(Sample("called-another", "Mismatched")));

        var catalog = await _store.ListAsync();

        Assert.Empty(catalog.Recipes);

        var broken = Assert.Single(catalog.Broken);
        Assert.Contains(broken.Problems, p => p.Contains("called-another"));
    }

    [Fact]
    public async Task Refuses_an_id_that_is_not_safe_as_a_file_name()
    {
        var recipe = Sample() with { Id = "../escape" };

        await Assert.ThrowsAsync<ArgumentException>(
            () => _store.SaveAsync(recipe, "CONTOSO\\admin"));
    }

    [Fact]
    public async Task Creates_the_repository_with_a_readme_and_no_remote()
    {
        await _store.ListAsync();

        Assert.True(File.Exists(Path.Combine(_repositoryPath, "README.md")));

        using var repository = new Repository(_repositoryPath);

        // A recipe describes real domain policy (D10).
        Assert.Empty(repository.Network.Remotes);
    }

    [Fact]
    public async Task An_empty_repository_lists_nothing_rather_than_failing()
    {
        var catalog = await _store.ListAsync();

        Assert.Empty(catalog.Recipes);
        Assert.Empty(catalog.Broken);
    }
}
