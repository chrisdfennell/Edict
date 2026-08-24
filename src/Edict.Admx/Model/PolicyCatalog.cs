namespace Edict.Admx.Model;

/// <summary>Which half of policy a setting belongs to.</summary>
public enum PolicyClass
{
    Machine,
    User,

    /// <summary>Defined for both halves. The operator chooses which one to write.</summary>
    Both,
}

/// <summary>The kinds of input an Administrative Template policy can present.</summary>
public enum PolicyElementKind
{
    Boolean,
    Decimal,
    LongDecimal,
    Text,
    MultiText,
    Enum,
    List,
}

/// <summary>One choice in an enum element, with the registry value it writes.</summary>
/// <param name="ValueList">
/// Extra values the choice writes beyond its own. Uncommon but real — Windows
/// Media Player's proxy settings use it — and omitting them writes a policy that
/// configures only part of what it claims to.
/// </param>
public sealed record PolicyEnumOption(
    string DisplayName,
    RegistryValue Value,
    IReadOnlyList<PolicyRegistryWrite> ValueList)
{
    /// <summary>
    /// Normalised so it is never null. It arrives null when deserialised from a
    /// cached catalogue written before this field existed: positional record
    /// parameters are set through the constructor, so a missing JSON property
    /// becomes null rather than falling back to an initialiser.
    /// </summary>
    public IReadOnlyList<PolicyRegistryWrite> ValueList { get; init; } = ValueList ?? [];
}

/// <summary>
/// A registry value an ADMX construct writes. <paramref name="IsDelete"/> means the
/// value is removed rather than written, which ADMX expresses as &lt;delete/&gt;.
/// </summary>
public sealed record RegistryValue(RegistryValueKind Kind, string? StringValue, long NumberValue, bool IsDelete)
{
    public static RegistryValue Delete() => new(RegistryValueKind.String, null, 0, true);

    public static RegistryValue Number(long value) => new(RegistryValueKind.Number, null, value, false);

    public static RegistryValue Text(string value) => new(RegistryValueKind.String, value, 0, false);

    public override string ToString() => IsDelete
        ? "(delete)"
        : Kind == RegistryValueKind.Number
            ? NumberValue.ToString()
            : StringValue ?? string.Empty;
}

public enum RegistryValueKind
{
    String,
    Number,
}

/// <summary>
/// One configurable input within a policy — the things GPMC shows in the lower-left
/// pane when a policy is Enabled.
/// </summary>
public sealed record PolicyElement
{
    public required string Id { get; init; }
    public required PolicyElementKind Kind { get; init; }

    /// <summary>Label from the ADML presentation table, where one exists.</summary>
    public string? Label { get; init; }

    /// <summary>Registry value this element writes. Null for list elements, which write many.</summary>
    public string? ValueName { get; init; }

    /// <summary>Set when the element writes under a different key from its policy.</summary>
    public string? RegistryKey { get; init; }

    public bool Required { get; init; }

    // Decimal constraints.
    public long? MinValue { get; init; }
    public long? MaxValue { get; init; }

    // Text constraints.
    public int? MaxLength { get; init; }

    /// <summary>True when a text element writes REG_EXPAND_SZ.</summary>
    public bool Expandable { get; init; }

    /// <summary>True when a numeric element writes its value as text rather than a DWORD.</summary>
    public bool StoreAsText { get; init; }

    /// <summary>What a checkbox writes when ticked. Defaults to DWORD 1 when unstated.</summary>
    public RegistryValue? TrueValue { get; init; }

    /// <summary>What a checkbox writes when cleared. Defaults to DWORD 0 when unstated.</summary>
    public RegistryValue? FalseValue { get; init; }

    /// <summary>Extra values written alongside <see cref="TrueValue"/>.</summary>
    public IReadOnlyList<PolicyRegistryWrite> TrueList { get; init; } = [];

    /// <summary>Extra values written alongside <see cref="FalseValue"/>.</summary>
    public IReadOnlyList<PolicyRegistryWrite> FalseList { get; init; } = [];

    /// <summary>Choices, for <see cref="PolicyElementKind.Enum"/>.</summary>
    public IReadOnlyList<PolicyEnumOption> Options { get; init; } = [];

    /// <summary>For list elements: whether each entry supplies its own value name.</summary>
    public bool ExplicitValue { get; init; }

    /// <summary>For list elements: the prefix applied to generated value names.</summary>
    public string? ValuePrefix { get; init; }

    /// <summary>Default drawn from the ADML presentation, rendered for display.</summary>
    public string? DefaultValue { get; init; }
}

/// <summary>
/// A single Administrative Template policy setting with every reference resolved:
/// display strings from the ADML, category path walked to the root, and supported-on
/// text looked up across namespaces.
/// </summary>
public sealed record PolicyDefinition
{
    /// <summary>Stable identity: "namespace:name". Survives catalog rebuilds.</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }
    public required string Namespace { get; init; }
    public required string DisplayName { get; init; }

    public string? ExplainText { get; init; }

    /// <summary>Human-readable category path, e.g. "Windows Components / Attachment Manager".</summary>
    public required string CategoryPath { get; init; }

    public string? SupportedOn { get; init; }
    public required PolicyClass Class { get; init; }

    /// <summary>Registry key the policy writes under, relative to the hive.</summary>
    public required string RegistryKey { get; init; }

    /// <summary>The policy's own value. Null when the policy only writes elements.</summary>
    public string? ValueName { get; init; }

    /// <summary>What is written when the policy is Enabled, when ADMX states it explicitly.</summary>
    public RegistryValue? EnabledValue { get; init; }

    /// <summary>What is written when the policy is Disabled, when ADMX states it explicitly.</summary>
    public RegistryValue? DisabledValue { get; init; }

    public IReadOnlyList<PolicyElement> Elements { get; init; } = [];

    /// <summary>Extra values written when the policy is Enabled.</summary>
    public IReadOnlyList<PolicyRegistryWrite> EnabledList { get; init; } = [];

    /// <summary>Extra values written when the policy is Disabled.</summary>
    public IReadOnlyList<PolicyRegistryWrite> DisabledList { get; init; } = [];

    /// <summary>The .admx file this came from — useful when a setting looks wrong.</summary>
    public required string SourceFile { get; init; }
}

/// <summary>
/// A single registry write declared by an ADMX enabledList/disabledList. Captured
/// now because Slice 3's backup emitter needs it, and rediscovering that it was
/// dropped would be an expensive surprise.
/// </summary>
public sealed record PolicyRegistryWrite(string? RegistryKey, string ValueName, RegistryValue Value);

/// <summary>A resolved category node, kept so the UI can browse as well as search.</summary>
public sealed record PolicyCategory
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Namespace { get; init; }
    public required string DisplayName { get; init; }
    public string? ParentId { get; init; }
    public required string Path { get; init; }
}

/// <summary>
/// Everything parsed from one policy definitions folder, plus anything that went
/// wrong doing it. Problems are carried rather than thrown: one malformed ADMX
/// among hundreds should not cost the operator the whole catalogue.
/// </summary>
public sealed record PolicyCatalog
{
    public required IReadOnlyList<PolicyDefinition> Policies { get; init; }
    public required IReadOnlyList<PolicyCategory> Categories { get; init; }
    public required IReadOnlyList<CatalogProblem> Problems { get; init; }

    /// <summary>Where the definitions were read from.</summary>
    public required string SourcePath { get; init; }

    /// <summary>True when <see cref="SourcePath"/> is the domain Central Store.</summary>
    public required bool IsCentralStore { get; init; }

    /// <summary>The ADML language actually used, which may be the fallback.</summary>
    public required string Language { get; init; }
}

public enum CatalogProblemSeverity
{
    /// <summary>Parsed, but something is missing or unresolvable.</summary>
    Warning,

    /// <summary>The file could not be used at all.</summary>
    Error,
}

public sealed record CatalogProblem(
    CatalogProblemSeverity Severity,
    string File,
    string Message);
