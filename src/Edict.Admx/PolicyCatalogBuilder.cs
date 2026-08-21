using System.Text.RegularExpressions;
using Edict.Admx.Model;

namespace Edict.Admx;

/// <summary>An .admx paired with the .adml that localizes it.</summary>
public sealed record AdmxPair(AdmxDocument Admx, AdmlDocument? Adml);

/// <summary>
/// Turns raw parsed files into a resolved <see cref="PolicyCatalog"/>.
///
/// This has to happen across the whole store rather than file by file: categories
/// and supported-on definitions are routinely referenced across namespaces, so
/// AttachmentManager.admx parents its category onto one declared in Windows.admx.
/// Nothing can be resolved until everything is loaded.
/// </summary>
public sealed partial class PolicyCatalogBuilder
{
    public const string PathSeparator = " / ";

    [GeneratedRegex(@"^\$\(string\.(?<id>.+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex StringReference();

    [GeneratedRegex(@"^\$\(presentation\.(?<id>.+)\)$", RegexOptions.CultureInvariant)]
    private static partial Regex PresentationReference();

    private readonly List<CatalogProblem> _problems = [];

    /// <summary>Namespace to the pair that declares it.</summary>
    private readonly Dictionary<string, AdmxPair> _byNamespace = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>"namespace:name" to the category and the pair that declares it.</summary>
    private readonly Dictionary<string, (AdmxCategory Category, AdmxPair Owner)> _categories =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolved category paths, memoized while walking parents.</summary>
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);

    public PolicyCatalog Build(
        IReadOnlyList<AdmxPair> pairs,
        string sourcePath,
        bool isCentralStore,
        string language,
        IReadOnlyList<CatalogProblem>? priorProblems = null)
    {
        if (priorProblems is not null)
        {
            _problems.AddRange(priorProblems);
        }

        foreach (var pair in pairs)
        {
            if (!_byNamespace.TryAdd(pair.Admx.TargetNamespace, pair))
            {
                _problems.Add(new CatalogProblem(
                    CatalogProblemSeverity.Warning,
                    pair.Admx.FileName,
                    $"Namespace '{pair.Admx.TargetNamespace}' is already declared by " +
                    $"'{_byNamespace[pair.Admx.TargetNamespace].Admx.FileName}'. This file's " +
                    "categories and supported-on definitions were ignored."));
                continue;
            }

            foreach (var category in pair.Admx.Categories)
            {
                _categories[Key(pair.Admx.TargetNamespace, category.Name)] = (category, pair);
            }
        }

        var categories = _categories
            .Select(entry => new PolicyCategory
            {
                Id = entry.Key,
                Name = entry.Value.Category.Name,
                Namespace = entry.Value.Owner.Admx.TargetNamespace,
                DisplayName = ResolveString(
                    entry.Value.Category.DisplayName, entry.Value.Owner, entry.Value.Category.Name),
                ParentId = ResolveReference(entry.Value.Category.ParentRef, entry.Value.Owner),
                Path = ResolvePath(entry.Key, []),
            })
            .OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var policies = new List<PolicyDefinition>();

        foreach (var pair in pairs)
        {
            foreach (var policy in pair.Admx.Policies)
            {
                policies.Add(BuildPolicy(policy, pair));
            }
        }

        policies.Sort(static (a, b) =>
            string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));

        return new PolicyCatalog
        {
            Policies = policies,
            Categories = categories,
            Problems = _problems,
            SourcePath = sourcePath,
            IsCentralStore = isCentralStore,
            Language = language,
        };
    }

    private PolicyDefinition BuildPolicy(AdmxPolicy policy, AdmxPair owner)
    {
        var categoryId = ResolveReference(policy.ParentCategoryRef, owner);

        var categoryPath = categoryId is not null && _categories.ContainsKey(categoryId)
            ? ResolvePath(categoryId, [])
            : "(uncategorised)";

        if (categoryId is not null && !_categories.ContainsKey(categoryId))
        {
            _problems.Add(new CatalogProblem(
                CatalogProblemSeverity.Warning,
                owner.Admx.FileName,
                $"Policy '{policy.Name}' references category '{policy.ParentCategoryRef}', " +
                "which was not found in any loaded file."));
        }

        var presentation = ResolvePresentation(policy.PresentationRef, owner);

        return new PolicyDefinition
        {
            Id = Key(owner.Admx.TargetNamespace, policy.Name),
            Name = policy.Name,
            Namespace = owner.Admx.TargetNamespace,
            DisplayName = ResolveString(policy.DisplayName, owner, policy.Name),
            ExplainText = policy.ExplainText is null ? null : ResolveString(policy.ExplainText, owner, null),
            CategoryPath = categoryPath,
            SupportedOn = ResolveSupportedOn(policy.SupportedOnRef, owner),
            Class = policy.Class,
            RegistryKey = policy.Key,
            ValueName = policy.ValueName,
            EnabledValue = policy.EnabledValue,
            DisabledValue = policy.DisabledValue,
            EnabledList = policy.EnabledList,
            DisabledList = policy.DisabledList,
            Elements = policy.Elements.Select(e => BuildElement(e, owner, presentation)).ToList(),
            SourceFile = owner.Admx.FileName,
        };
    }

    private PolicyElement BuildElement(AdmxElement element, AdmxPair owner, AdmlPresentation? presentation)
    {
        AdmlPresentationItem? presentationItem = null;

        if (presentation is not null && presentation.Items.TryGetValue(element.Id, out var found))
        {
            presentationItem = found;
        }

        return new PolicyElement
        {
            Id = element.Id,
            Kind = element.Kind,
            Label = presentationItem?.Label,
            ValueName = element.ValueName,
            RegistryKey = element.Key,
            Required = element.Required,
            MinValue = element.MinValue,
            MaxValue = element.MaxValue,
            MaxLength = element.MaxLength,
            Expandable = element.Expandable,
            StoreAsText = element.StoreAsText,
            ExplicitValue = element.ExplicitValue,
            ValuePrefix = element.ValuePrefix,
            TrueValue = element.TrueValue,
            FalseValue = element.FalseValue,
            TrueList = element.TrueList,
            FalseList = element.FalseList,
            DefaultValue = presentationItem?.DefaultValue,
            Options = element.Items
                .Select(i => new PolicyEnumOption(
                    ResolveString(i.DisplayName, owner, i.DisplayName),
                    i.Value,
                    i.ValueList))
                .ToList(),
        };
    }

    private string? ResolveSupportedOn(string? reference, AdmxPair owner)
    {
        if (reference is null)
        {
            return null;
        }

        var (ns, name) = SplitReference(reference, owner);
        if (ns is null)
        {
            return null;
        }

        if (!_byNamespace.TryGetValue(ns, out var declaring))
        {
            _problems.Add(new CatalogProblem(
                CatalogProblemSeverity.Warning,
                owner.Admx.FileName,
                $"Supported-on reference '{reference}' names namespace '{ns}', which was not loaded."));
            return null;
        }

        var definition = declaring.Admx.SupportedOn
            .FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

        return definition is null
            ? null
            : ResolveString(definition.DisplayName, declaring, definition.Name);
    }

    /// <summary>
    /// Walks a category's parents to build its display path. <paramref name="visiting"/>
    /// guards against a cycle, which would otherwise hang the whole refresh.
    /// </summary>
    private string ResolvePath(string categoryId, HashSet<string> visiting)
    {
        if (_paths.TryGetValue(categoryId, out var cached))
        {
            return cached;
        }

        if (!_categories.TryGetValue(categoryId, out var entry))
        {
            return "(uncategorised)";
        }

        var displayName = ResolveString(entry.Category.DisplayName, entry.Owner, entry.Category.Name);

        if (!visiting.Add(categoryId))
        {
            _problems.Add(new CatalogProblem(
                CatalogProblemSeverity.Warning,
                entry.Owner.Admx.FileName,
                $"Category '{entry.Category.Name}' is part of a parent cycle. " +
                "Its path was truncated."));
            return displayName;
        }

        var parentId = ResolveReference(entry.Category.ParentRef, entry.Owner);

        var path = parentId is not null && _categories.ContainsKey(parentId)
            ? ResolvePath(parentId, visiting) + PathSeparator + displayName
            : displayName;

        visiting.Remove(categoryId);
        _paths[categoryId] = path;

        return path;
    }

    /// <summary>Turns "prefix:name" or a bare "name" into a "namespace:name" key.</summary>
    private string? ResolveReference(string? reference, AdmxPair owner)
    {
        if (reference is null)
        {
            return null;
        }

        var (ns, name) = SplitReference(reference, owner);
        return ns is null ? null : Key(ns, name);
    }

    private (string? Namespace, string Name) SplitReference(string reference, AdmxPair owner)
    {
        var separator = reference.IndexOf(':');

        if (separator < 0)
        {
            // Unprefixed references are local to the declaring file.
            return (owner.Admx.TargetNamespace, reference);
        }

        var prefix = reference[..separator];
        var name = reference[(separator + 1)..];

        if (owner.Admx.Usings.TryGetValue(prefix, out var ns))
        {
            return (ns, name);
        }

        _problems.Add(new CatalogProblem(
            CatalogProblemSeverity.Warning,
            owner.Admx.FileName,
            $"Reference '{reference}' uses prefix '{prefix}', which the file does not declare."));

        return (null, name);
    }

    /// <summary>
    /// Resolves "$(string.X)" against the owning file's .adml. Anything that is not a
    /// reference is already literal text and passes through.
    /// </summary>
    private string ResolveString(string raw, AdmxPair owner, string? fallback)
    {
        var match = StringReference().Match(raw);

        if (!match.Success)
        {
            return raw;
        }

        var id = match.Groups["id"].Value;

        if (owner.Adml is null)
        {
            _problems.Add(new CatalogProblem(
                CatalogProblemSeverity.Warning,
                owner.Admx.FileName,
                "No .adml was found for this file, so its display names are unresolved."));
            return fallback ?? id;
        }

        if (owner.Adml.Strings.TryGetValue(id, out var value))
        {
            return value;
        }

        _problems.Add(new CatalogProblem(
            CatalogProblemSeverity.Warning,
            owner.Adml.FileName,
            $"String '{id}' is referenced but not defined."));

        return fallback ?? id;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Style", "IDE0072", Justification = "Presentation lookup is intentionally lenient.")]
    private AdmlPresentation? ResolvePresentation(string? reference, AdmxPair owner)
    {
        if (reference is null || owner.Adml is null)
        {
            return null;
        }

        var match = PresentationReference().Match(reference);
        var id = match.Success ? match.Groups["id"].Value : reference;

        return owner.Adml.Presentations.TryGetValue(id, out var presentation) ? presentation : null;
    }

    private static string Key(string ns, string name) => $"{ns}:{name}";
}
