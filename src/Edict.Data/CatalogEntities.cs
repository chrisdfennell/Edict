namespace Edict.Data;

/// <summary>
/// A cached policy definition. The columns are the ones search results and filters
/// need; <see cref="DetailJson"/> carries the full
/// <see cref="Admx.Model.PolicyDefinition"/> including elements and registry values.
///
/// This is a cache of files on disk, never a source of truth — it can be deleted
/// and rebuilt at any time.
/// </summary>
public sealed class PolicyRecord
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string Namespace { get; set; }
    public required string DisplayName { get; set; }
    public string? ExplainText { get; set; }
    public required string CategoryPath { get; set; }
    public string? SupportedOn { get; set; }
    public required string PolicyClass { get; set; }
    public required string RegistryKey { get; set; }
    public string? ValueName { get; set; }
    public required string SourceFile { get; set; }
    public int ElementCount { get; set; }

    /// <summary>
    /// Identifier fragments indexed alongside the display name so that searching
    /// "encrypt" finds a policy named NoEncryptOnMove. See <see cref="SearchText"/>.
    /// </summary>
    public required string Keywords { get; set; }

    public required string DetailJson { get; set; }
}

public sealed class CategoryRecord
{
    public required string Id { get; set; }
    public required string DisplayName { get; set; }
    public required string Path { get; set; }
    public string? ParentId { get; set; }
    public int PolicyCount { get; set; }
}

/// <summary>Single-row record describing the last successful refresh.</summary>
public sealed class CatalogMetadata
{
    public int Id { get; set; }
    public DateTimeOffset RefreshedAt { get; set; }
    public required string SourcePath { get; set; }
    public bool IsCentralStore { get; set; }
    public required string Language { get; set; }
    public int PolicyCount { get; set; }
    public int CategoryCount { get; set; }
    public int WarningCount { get; set; }
    public int ErrorCount { get; set; }

    /// <summary>Serialized <see cref="Admx.Model.CatalogProblem"/> list from the refresh.</summary>
    public required string ProblemsJson { get; set; }
}
