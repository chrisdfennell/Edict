namespace Edict.Admx.Model;

/// <summary>
/// One .admx file, parsed but not resolved. References to display strings and to
/// categories in other namespaces are still raw here — resolving them needs every
/// file loaded, which is <see cref="PolicyCatalogBuilder"/>'s job.
/// </summary>
public sealed record AdmxDocument
{
    public required string FileName { get; init; }
    public required string TargetPrefix { get; init; }
    public required string TargetNamespace { get; init; }

    /// <summary>Prefix to namespace, from the file's policyNamespaces/using entries.</summary>
    public required IReadOnlyDictionary<string, string> Usings { get; init; }

    public required IReadOnlyList<AdmxCategory> Categories { get; init; }
    public required IReadOnlyList<AdmxSupportedOn> SupportedOn { get; init; }
    public required IReadOnlyList<AdmxPolicy> Policies { get; init; }
}

public sealed record AdmxCategory(string Name, string DisplayName, string? ParentRef);

public sealed record AdmxSupportedOn(string Name, string DisplayName);

public sealed record AdmxPolicy
{
    public required string Name { get; init; }
    public required PolicyClass Class { get; init; }
    public required string DisplayName { get; init; }
    public string? ExplainText { get; init; }
    public string? PresentationRef { get; init; }
    public required string Key { get; init; }
    public string? ValueName { get; init; }
    public string? ParentCategoryRef { get; init; }
    public string? SupportedOnRef { get; init; }
    public RegistryValue? EnabledValue { get; init; }
    public RegistryValue? DisabledValue { get; init; }
    public IReadOnlyList<PolicyRegistryWrite> EnabledList { get; init; } = [];
    public IReadOnlyList<PolicyRegistryWrite> DisabledList { get; init; } = [];
    public IReadOnlyList<AdmxElement> Elements { get; init; } = [];
}

public sealed record AdmxElement
{
    public required string Id { get; init; }
    public required PolicyElementKind Kind { get; init; }
    public string? ValueName { get; init; }
    public string? Key { get; init; }
    public bool Required { get; init; }
    public long? MinValue { get; init; }
    public long? MaxValue { get; init; }
    public int? MaxLength { get; init; }
    public bool Expandable { get; init; }
    public bool StoreAsText { get; init; }
    public bool ExplicitValue { get; init; }
    public string? ValuePrefix { get; init; }
    public RegistryValue? TrueValue { get; init; }
    public RegistryValue? FalseValue { get; init; }
    public IReadOnlyList<PolicyRegistryWrite> TrueList { get; init; } = [];
    public IReadOnlyList<PolicyRegistryWrite> FalseList { get; init; } = [];

    /// <summary>Enum choices. Display names are still raw $(string.X) references.</summary>
    public IReadOnlyList<AdmxEnumItem> Items { get; init; } = [];
}

public sealed record AdmxEnumItem(
    string DisplayName,
    RegistryValue Value,
    IReadOnlyList<PolicyRegistryWrite> ValueList);

/// <summary>One .adml file: the localized strings and the presentation layouts.</summary>
public sealed record AdmlDocument
{
    public required string FileName { get; init; }

    /// <summary>String id to localized text.</summary>
    public required IReadOnlyDictionary<string, string> Strings { get; init; }

    /// <summary>Presentation id to the labels and defaults for its elements.</summary>
    public required IReadOnlyDictionary<string, AdmlPresentation> Presentations { get; init; }
}

/// <summary>
/// The layout for one policy's inputs. Keyed by element refId so labels and
/// defaults can be attached to the matching ADMX element.
/// </summary>
public sealed record AdmlPresentation(
    string Id,
    IReadOnlyDictionary<string, AdmlPresentationItem> Items);

public sealed record AdmlPresentationItem(string RefId, string? Label, string? DefaultValue);
