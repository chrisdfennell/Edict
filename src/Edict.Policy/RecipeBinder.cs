using Edict.Admx.Model;

namespace Edict.Policy;

/// <param name="Missing">
/// Settings whose policy the catalog no longer holds. Reported rather than
/// skipped: a recipe that quietly applies four of its five settings is the
/// failure this project exists to prevent.
/// </param>
public sealed record RecipeBindResult(
    IReadOnlyList<(PolicyDefinition Policy, PolicySelection Selection)> Staged,
    IReadOnlyList<string> Problems,
    IReadOnlyList<RecipeSetting> Missing)
{
    public bool IsValid => Problems.Count == 0 && Missing.Count == 0;
}

/// <summary>
/// Turns a recipe plus the operator's parameter values into staged settings,
/// against whatever the ADMX catalog currently holds.
/// </summary>
/// <remarks>
/// The catalog is passed in as a lookup rather than a dependency, so this can be
/// tested against a handful of policies without a database.
///
/// Binding produces exactly what staging a setting by hand produces, so a recipe
/// goes through the same change set, the same preview and the same backup. There
/// is deliberately no path from a recipe straight to the domain.
/// </remarks>
public static class RecipeBinder
{
    public static IReadOnlyDictionary<string, string?> DefaultValues(Recipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        return recipe.Parameters.ToDictionary(
            p => p.Name,
            p => p.Default,
            StringComparer.OrdinalIgnoreCase);
    }

    public static RecipeBindResult Bind(
        Recipe recipe,
        IReadOnlyDictionary<string, string?> values,
        Func<string, PolicyDefinition?> lookup)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(lookup);

        var problems = new List<string>();
        var missing = new List<RecipeSetting>();
        var staged = new List<(PolicyDefinition, PolicySelection)>();

        foreach (var parameter in recipe.Parameters)
        {
            values.TryGetValue(parameter.Name, out var supplied);

            if (RecipeTemplate.ValidateValue(parameter, supplied) is { } problem)
            {
                problems.Add($"{parameter.Label}: {problem}");
            }
        }

        // Nothing is bound while a parameter is wrong. Substituting a bad value
        // would produce settings that look right in the preview.
        if (problems.Count > 0)
        {
            return new RecipeBindResult([], problems, []);
        }

        foreach (var setting in recipe.Settings)
        {
            var policy = lookup(setting.PolicyId);

            if (policy is null)
            {
                missing.Add(setting);
                continue;
            }

            var context = setting.PolicyName ?? policy.DisplayName;
            var elementValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

            foreach (var (element, template) in setting.ElementValues)
            {
                elementValues[element] = RecipeTemplate.Substitute(
                    template, values, $"{context} ({element})", problems);
            }

            var selection = new PolicySelection(
                policy.Id, setting.State, setting.Hive, elementValues);

            // Emitting here catches a value that is legal for the parameter but not
            // for the policy — a number inside the recipe's own bounds but outside
            // the ADMX-declared range, say. Better here than in the preview.
            foreach (var emitProblem in PolicyValueEmitter.Emit(policy, selection).Problems)
            {
                problems.Add($"{context}: {emitProblem}");
            }

            staged.Add((policy, selection));
        }

        return new RecipeBindResult(staged, problems, missing);
    }

    /// <summary>
    /// Builds a recipe from what is currently staged, so a configuration that has
    /// been worked out once can be repeated.
    /// </summary>
    /// <remarks>
    /// Captured values are literal. Turning one into a parameter is a deliberate
    /// act of editing afterwards, because only the operator knows which values are
    /// the variable ones.
    /// </remarks>
    public static Recipe Capture(
        string id,
        string name,
        string? description,
        IEnumerable<(PolicyDefinition Policy, PolicySelection Selection)> staged)
    {
        ArgumentNullException.ThrowIfNull(staged);

        return new Recipe(
            Recipe.CurrentSchemaVersion,
            id,
            name,
            description,
            [],
            [.. staged
                .Select(s => new RecipeSetting(
                    s.Policy.Id,
                    s.Policy.DisplayName,
                    s.Selection.State,
                    s.Selection.Hive,
                    new Dictionary<string, string?>(s.Selection.ElementValues, StringComparer.OrdinalIgnoreCase)))
                .OrderBy(s => s.PolicyName ?? s.PolicyId, StringComparer.OrdinalIgnoreCase)]);
    }
}
