using System.Text.Json;
using System.Text.Json.Serialization;

namespace Edict.Policy;

/// <summary>What kind of value a recipe parameter takes.</summary>
public enum RecipeParameterType
{
    Text,
    Number,
    Choice,
    Boolean,
}

/// <summary>
/// One value the operator supplies when applying a recipe.
/// </summary>
/// <param name="Choices">The permitted values, for <see cref="RecipeParameterType.Choice"/>.</param>
public sealed record RecipeParameter(
    string Name,
    string Label,
    string? Help,
    RecipeParameterType Type,
    string? Default,
    IReadOnlyList<string> Choices,
    long? Minimum,
    long? Maximum);

/// <summary>
/// One policy a recipe configures, with parameter placeholders still in place.
/// </summary>
/// <param name="PolicyName">
/// Recorded for legibility only. If the catalog no longer holds
/// <paramref name="PolicyId"/>, this is what lets the operator be told which
/// setting has gone missing rather than just a GUID-like string.
/// </param>
public sealed record RecipeSetting(
    string PolicyId,
    string? PolicyName,
    PolicyState State,
    PolicyHive Hive,
    IReadOnlyDictionary<string, string?> ElementValues);

/// <summary>
/// A parameterised, repeatable set of Administrative Template settings.
/// </summary>
/// <remarks>
/// A recipe is not a GPO and does not name one. It is applied <em>to</em> a GPO
/// through the ordinary change set, so it inherits the backup, the preview and the
/// read-back rather than becoming a second way to write to the domain.
/// </remarks>
public sealed record Recipe(
    int SchemaVersion,
    string Id,
    string Name,
    string? Description,
    IReadOnlyList<RecipeParameter> Parameters,
    IReadOnlyList<RecipeSetting> Settings)
{
    /// <summary>The only schema version this build understands.</summary>
    public const int CurrentSchemaVersion = 1;
}

/// <param name="Problems">
/// Anything that makes the recipe unusable. A recipe with problems is not
/// returned: half a recipe applied to a GPO is worse than none.
/// </param>
/// <param name="Warnings">
/// Things worth saying that do not make the recipe wrong, such as a parameter
/// nothing refers to.
/// </param>
public sealed record RecipeParseResult(
    Recipe? Recipe,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Warnings)
{
    public bool IsValid => Recipe is not null && Problems.Count == 0;
}

/// <summary>
/// Reads and writes recipe JSON, validating as it goes.
/// </summary>
/// <remarks>
/// Nothing here throws on bad content. A recipe file is something a person can
/// edit by hand, so a malformed one has to produce an explanation rather than a
/// stack trace.
/// </remarks>
public static class RecipeFile
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static RecipeParseResult Parse(string json)
    {
        RecipeDocument? document;

        try
        {
            document = JsonSerializer.Deserialize<RecipeDocument>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            return new RecipeParseResult(null, [$"This is not valid JSON: {ex.Message}"], []);
        }

        if (document is null)
        {
            return new RecipeParseResult(null, ["The file is empty."], []);
        }

        return Validate(document);
    }

    public static string Write(Recipe recipe)
    {
        ArgumentNullException.ThrowIfNull(recipe);

        var document = new RecipeDocument
        {
            SchemaVersion = recipe.SchemaVersion,
            Id = recipe.Id,
            Name = recipe.Name,
            Description = recipe.Description,
            Parameters = [.. recipe.Parameters.Select(p => new RecipeParameterDocument
            {
                Name = p.Name,
                Label = p.Label,
                Help = p.Help,
                Type = p.Type.ToString(),
                Default = p.Default,
                Choices = p.Choices.Count == 0 ? null : [.. p.Choices],
                Minimum = p.Minimum,
                Maximum = p.Maximum,
            })],
            Settings = [.. recipe.Settings.Select(s => new RecipeSettingDocument
            {
                PolicyId = s.PolicyId,
                PolicyName = s.PolicyName,
                State = s.State.ToString(),
                Hive = s.Hive.ToString(),
                ElementValues = s.ElementValues.Count == 0
                    ? null
                    : s.ElementValues.ToDictionary(kv => kv.Key, kv => kv.Value),
            })],
        };

        return JsonSerializer.Serialize(document, WriteOptions);
    }

    /// <summary>
    /// True when <paramref name="id"/> is safe to use as a file name and stable
    /// enough to be referred to from elsewhere.
    /// </summary>
    public static bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id)
        && id.Length <= 64
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        && char.IsAsciiLetterOrDigit(id[0]);

    private static RecipeParseResult Validate(RecipeDocument document)
    {
        var problems = new List<string>();
        var warnings = new List<string>();

        if (document.SchemaVersion != Recipe.CurrentSchemaVersion)
        {
            // Refused rather than guessed at. A recipe written by a later build may
            // mean something different by the same fields.
            problems.Add(
                $"This recipe is schema version {document.SchemaVersion}; this build of Edict "
                + $"understands version {Recipe.CurrentSchemaVersion}.");

            return new RecipeParseResult(null, problems, warnings);
        }

        if (!IsValidId(document.Id))
        {
            problems.Add(
                "'id' must be present and contain only letters, digits, hyphens and underscores, "
                + "starting with a letter or digit — it is used as the file name.");
        }

        if (string.IsNullOrWhiteSpace(document.Name))
        {
            problems.Add("'name' is required.");
        }

        var parameters = ReadParameters(document, problems);
        var settings = ReadSettings(document, problems);

        var declared = parameters
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var setting in settings)
        {
            foreach (var (element, value) in setting.ElementValues)
            {
                var references = RecipeTemplate.References(value, out var malformed);

                foreach (var reference in references)
                {
                    referenced.Add(reference);

                    if (!declared.Contains(reference))
                    {
                        problems.Add(
                            $"'{setting.PolicyName ?? setting.PolicyId}' uses a parameter "
                            + $"'{reference}' in '{element}' that the recipe does not declare.");
                    }
                }

                if (malformed)
                {
                    problems.Add(
                        $"'{setting.PolicyName ?? setting.PolicyId}' has an unclosed parameter "
                        + $"placeholder in '{element}'.");
                }
            }
        }

        foreach (var unused in declared.Where(d => !referenced.Contains(d)))
        {
            warnings.Add($"Parameter '{unused}' is declared but nothing uses it.");
        }

        if (settings.Count == 0 && problems.Count == 0)
        {
            problems.Add("A recipe with no settings would do nothing.");
        }

        if (problems.Count > 0)
        {
            return new RecipeParseResult(null, problems, warnings);
        }

        return new RecipeParseResult(
            new Recipe(
                document.SchemaVersion,
                document.Id!,
                document.Name!,
                string.IsNullOrWhiteSpace(document.Description) ? null : document.Description,
                parameters,
                settings),
            problems,
            warnings);
    }

    private static List<RecipeParameter> ReadParameters(RecipeDocument document, List<string> problems)
    {
        var parameters = new List<RecipeParameter>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in document.Parameters ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Name))
            {
                problems.Add("A parameter has no name.");
                continue;
            }

            var name = dto.Name.Trim();

            if (!char.IsAsciiLetter(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                problems.Add(
                    $"Parameter '{name}' must start with a letter and contain only letters, "
                    + "digits and underscores.");
                continue;
            }

            if (!seen.Add(name))
            {
                problems.Add($"Parameter '{name}' is declared more than once.");
                continue;
            }

            if (!Enum.TryParse<RecipeParameterType>(dto.Type, ignoreCase: true, out var type))
            {
                problems.Add(
                    $"Parameter '{name}' has type '{dto.Type}', which is not one of "
                    + $"{string.Join(", ", Enum.GetNames<RecipeParameterType>())}.");
                continue;
            }

            var choices = dto.Choices ?? [];

            if (type == RecipeParameterType.Choice && choices.Count == 0)
            {
                problems.Add($"Parameter '{name}' is a choice but lists no choices.");
                continue;
            }

            if (type == RecipeParameterType.Number
                && dto.Minimum is { } min
                && dto.Maximum is { } max
                && min > max)
            {
                problems.Add($"Parameter '{name}' has a minimum ({min}) above its maximum ({max}).");
                continue;
            }

            var parameter = new RecipeParameter(
                name,
                string.IsNullOrWhiteSpace(dto.Label) ? name : dto.Label.Trim(),
                string.IsNullOrWhiteSpace(dto.Help) ? null : dto.Help,
                type,
                dto.Default,
                choices,
                dto.Minimum,
                dto.Maximum);

            // A default that is not a legal value would fail the moment the operator
            // opened the recipe, which is a worse place to find out than here.
            if (dto.Default is not null
                && RecipeTemplate.ValidateValue(parameter, dto.Default) is { } invalidDefault)
            {
                problems.Add($"Parameter '{name}' has a default that is not valid: {invalidDefault}");
                continue;
            }

            parameters.Add(parameter);
        }

        return parameters;
    }

    private static List<RecipeSetting> ReadSettings(RecipeDocument document, List<string> problems)
    {
        var settings = new List<RecipeSetting>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in document.Settings ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.PolicyId))
            {
                problems.Add("A setting has no policy id.");
                continue;
            }

            var policyId = dto.PolicyId.Trim();

            if (!Enum.TryParse<PolicyState>(dto.State, ignoreCase: true, out var state))
            {
                problems.Add(
                    $"'{dto.PolicyName ?? policyId}' has state '{dto.State}', which is not one of "
                    + $"{string.Join(", ", Enum.GetNames<PolicyState>())}.");
                continue;
            }

            if (!Enum.TryParse<PolicyHive>(dto.Hive, ignoreCase: true, out var hive))
            {
                problems.Add(
                    $"'{dto.PolicyName ?? policyId}' has hive '{dto.Hive}', which is not one of "
                    + $"{string.Join(", ", Enum.GetNames<PolicyHive>())}.");
                continue;
            }

            // The same policy twice in one recipe would mean the second silently won.
            if (!seen.Add($"{policyId}|{hive}"))
            {
                problems.Add(
                    $"'{dto.PolicyName ?? policyId}' appears more than once for {hive} settings.");
                continue;
            }

            settings.Add(new RecipeSetting(
                policyId,
                string.IsNullOrWhiteSpace(dto.PolicyName) ? null : dto.PolicyName,
                state,
                hive,
                dto.ElementValues ?? new Dictionary<string, string?>()));
        }

        return settings;
    }

    // --- On-disk shape. Kept separate from the model so the model can stay strict
    //     while the file is allowed to be wrong.

    private sealed class RecipeDocument
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("parameters")] public List<RecipeParameterDocument>? Parameters { get; set; }
        [JsonPropertyName("settings")] public List<RecipeSettingDocument>? Settings { get; set; }
    }

    private sealed class RecipeParameterDocument
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("help")] public string? Help { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("default")] public string? Default { get; set; }
        [JsonPropertyName("choices")] public List<string>? Choices { get; set; }
        [JsonPropertyName("minimum")] public long? Minimum { get; set; }
        [JsonPropertyName("maximum")] public long? Maximum { get; set; }
    }

    private sealed class RecipeSettingDocument
    {
        [JsonPropertyName("policyId")] public string? PolicyId { get; set; }
        [JsonPropertyName("policyName")] public string? PolicyName { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("hive")] public string? Hive { get; set; }
        [JsonPropertyName("elementValues")] public Dictionary<string, string?>? ElementValues { get; set; }
    }
}
