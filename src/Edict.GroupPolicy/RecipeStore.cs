using System.Text;
using Edict.Policy;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy;

public sealed class RecipeStoreOptions
{
    public const string SectionName = "Recipes";

    /// <summary>
    /// The git repository holding recipe definitions.
    /// </summary>
    /// <remarks>
    /// Its own repository rather than a folder inside the history repo. The history
    /// repo's commits <em>are</em> the record of what changed in the domain, and a
    /// timeline that interleaved "someone edited a template" with "this GPO
    /// changed" would answer neither question well. Local and given no remote, for
    /// the same reason as the history repo (D10): a recipe is domain policy in
    /// template form.
    /// </remarks>
    public string RepositoryPath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Edict",
        "recipes");
}

/// <param name="Warnings">Non-fatal notes from parsing, such as an unused parameter.</param>
public sealed record StoredRecipe(
    Recipe Recipe,
    string FileName,
    DateTimeOffset ModifiedAt,
    IReadOnlyList<string> Warnings);

/// <param name="Problems">Why the file could not be read as a recipe.</param>
public sealed record BrokenRecipe(string FileName, IReadOnlyList<string> Problems);

/// <summary>
/// Everything in the recipe repository: the ones that parsed, and the ones that
/// did not.
/// </summary>
public sealed record RecipeCatalog(
    IReadOnlyList<StoredRecipe> Recipes,
    IReadOnlyList<BrokenRecipe> Broken);

public interface IRecipeStore
{
    Task<RecipeCatalog> ListAsync(CancellationToken cancellationToken = default);

    Task<StoredRecipe?> GetAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Writes a recipe and commits it. Returns the commit id.</summary>
    Task<string?> SaveAsync(Recipe recipe, string author, CancellationToken cancellationToken = default);

    Task<string?> DeleteAsync(string id, string author, CancellationToken cancellationToken = default);
}

/// <summary>
/// Recipes on disk as JSON, in a git repository so every edit is recoverable.
/// </summary>
/// <remarks>
/// One file per recipe, named for its id, so <c>git log</c> follows a recipe
/// through renames of its display name and a diff reads as a change to that
/// recipe rather than to an opaque blob.
///
/// Unlike the history repository, a failure here is <em>not</em> swallowed. The
/// history is a record of something that already happened, so failing to write it
/// must not fail the change; a recipe save is the operator's whole intent, and
/// silently losing it would be worse than an error.
/// </remarks>
public sealed class RecipeStore : IRecipeStore
{
    private readonly RecipeStoreOptions _options;
    private readonly ILogger<RecipeStore> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RecipeStore(
        IOptions<RecipeStoreOptions> options,
        ILogger<RecipeStore> logger,
        TimeProvider time)
    {
        _options = options.Value;
        _logger = logger;
        _time = time;
    }

    public async Task<RecipeCatalog> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var path = EnsureRepository();

            var recipes = new List<StoredRecipe>();
            var broken = new List<BrokenRecipe>();

            foreach (var file in Directory.EnumerateFiles(path, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(file);

                string json;

                try
                {
                    json = File.ReadAllText(file);
                }
                catch (IOException ex)
                {
                    broken.Add(new BrokenRecipe(name, [$"The file could not be read: {ex.Message}"]));
                    continue;
                }

                var parsed = RecipeFile.Parse(json);

                if (parsed is { IsValid: true, Recipe: { } recipe })
                {
                    // A recipe whose id disagrees with its file name would be
                    // fetched by one name and saved under another.
                    if (!string.Equals(recipe.Id + ".json", name, StringComparison.OrdinalIgnoreCase))
                    {
                        broken.Add(new BrokenRecipe(
                            name,
                            [$"The file is named '{name}' but the recipe's id is '{recipe.Id}'. "
                             + $"Rename the file to '{recipe.Id}.json' or change the id."]));

                        continue;
                    }

                    recipes.Add(new StoredRecipe(
                        recipe,
                        name,
                        new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero),
                        parsed.Warnings));
                }
                else
                {
                    // Listed rather than hidden. A recipe that has quietly vanished
                    // from the list because of a typo is a support call.
                    broken.Add(new BrokenRecipe(name, parsed.Problems));
                }
            }

            return new RecipeCatalog(
                [.. recipes.OrderBy(r => r.Recipe.Name, StringComparer.CurrentCultureIgnoreCase)],
                broken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StoredRecipe?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        var catalog = await ListAsync(cancellationToken).ConfigureAwait(false);

        return catalog.Recipes.FirstOrDefault(r =>
            string.Equals(r.Recipe.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string?> SaveAsync(
        Recipe recipe,
        string author,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        if (!RecipeFile.IsValidId(recipe.Id))
        {
            throw new ArgumentException(
                $"'{recipe.Id}' is not usable as a recipe id.", nameof(recipe));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var repositoryPath = EnsureRepository();
            var file = Path.Combine(repositoryPath, $"{recipe.Id}.json");
            var existed = File.Exists(file);

            File.WriteAllText(file, RecipeFile.Write(recipe), new UTF8Encoding(false));

            return Commit(
                repositoryPath,
                existed ? $"Update recipe '{recipe.Name}'" : $"Add recipe '{recipe.Name}'",
                author);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> DeleteAsync(
        string id,
        string author,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var repositoryPath = EnsureRepository();
            var file = Path.Combine(repositoryPath, $"{id}.json");

            if (!File.Exists(file))
            {
                return null;
            }

            File.Delete(file);

            // The file is gone but the repository still has it, which is the point
            // of keeping recipes in git.
            return Commit(repositoryPath, $"Delete recipe '{id}'", author);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string? Commit(string repositoryPath, string message, string author)
    {
        using var repository = new Repository(repositoryPath);

        Commands.Stage(repository, "*");

        if (!repository.RetrieveStatus().IsDirty)
        {
            _logger.LogDebug("Nothing changed in the recipe repository; not committing.");
            return null;
        }

        var signature = new Signature(
            author,
            $"{author.Replace('\\', '_')}@edict.local",
            _time.GetUtcNow());

        var commit = repository.Commit(message, signature, signature);

        _logger.LogInformation("{Message} ({Commit})", message, commit.Sha[..7]);

        return commit.Sha;
    }

    private string EnsureRepository()
    {
        var path = _options.RepositoryPath;

        Directory.CreateDirectory(path);

        if (!Repository.IsValid(path))
        {
            Repository.Init(path);

            File.WriteAllText(
                Path.Combine(path, "README.md"),
                """
                # Edict recipes

                Parameterised templates of Administrative Template settings, one JSON
                file per recipe, named for the recipe's id.

                This repository has **no remote and must not be given one**. A recipe
                describes real domain policy.

                Applying a recipe does not write to the domain by itself: it stages
                settings into a change set, which is then previewed and applied like
                any other change, with the usual backup taken first.
                """,
                new UTF8Encoding(false));

            _logger.LogInformation("Created the recipe repository at {Path}", path);
        }

        return path;
    }
}
