namespace Edict.GroupPolicy.Models;

/// <summary>Which halves of a GPO are enabled. Mirrors the GroupPolicy module's GpoStatus.</summary>
public enum GpoStatus
{
    Unknown,
    AllSettingsEnabled,
    UserSettingsDisabled,
    ComputerSettingsDisabled,
    AllSettingsDisabled,
}

/// <summary>The kind of container a GPO is linked to.</summary>
public enum SomType
{
    Unknown,
    Domain,
    OrganizationalUnit,
    Site,
}

/// <summary>A permission a trustee holds on a GPO.</summary>
/// <summary>One WQL query out of a WMI filter, with the namespace it runs in.</summary>
public sealed record WmiFilterQuery(string Namespace, string Query);

/// <summary>
/// A WMI filter as defined in the domain, rather than as referenced by a GPO.
/// </summary>
/// <param name="RawQuery">
/// The unparsed msWMI-Parm2 value, kept so a filter whose queries we could not
/// pull apart can still be shown and assigned.
/// </param>
public sealed record WmiFilterDefinition(
    Guid Id,
    string Name,
    string? Description,
    IReadOnlyList<WmiFilterQuery> Queries,
    string? RawQuery,
    string? Author,
    string DistinguishedName,
    DateTimeOffset? ChangedAt);

/// <summary>What kind of directory object a trustee is.</summary>
/// <remarks>
/// Set-GPPermission needs this told to it — it does not work it out from the name
/// — and gets it wrong loudly rather than quietly if it disagrees.
/// </remarks>
public enum TrusteeType
{
    User,
    Group,
    Computer,
}

public enum GpoPermission
{
    Unknown,
    Read,
    Apply,
    Edit,
    EditDeleteModifySecurity,
}

/// <summary>
/// Directory (GPC) and SYSVOL (GPT) version numbers for one half of a GPO.
/// A mismatch means the two halves of the GPO are out of sync — usually a
/// failed replication or an interrupted write. GPMC does not surface this.
/// </summary>
public sealed record GpoVersion(int DirectoryVersion, int SysvolVersion)
{
    public bool InSync => DirectoryVersion == SysvolVersion;
}

public sealed record WmiFilterInfo(string Name, string? Description);

/// <summary>A single link from a scope of management to a GPO.</summary>
/// <param name="Order">
/// GPMC link order: 1 is highest precedence. See <see cref="GpLinkParser"/> for
/// how this is derived from the raw gPLink string.
/// </param>
public sealed record GpoLink(
    string SomName,
    string SomPath,
    string SomDistinguishedName,
    SomType SomType,
    int Order,
    bool Enabled,
    bool Enforced,
    bool SomBlocksInheritance);

public sealed record GpoTrustee(string Name, string? Sid, GpoPermission Permission, bool Denied);

/// <summary>
/// Everything Slice 1 knows about a GPO. Deliberately carries no settings —
/// reading policy contents starts in Slice 2.
/// </summary>
public sealed record GpoInfo
{
    public required Guid Id { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public required string Domain { get; init; }
    public string? Owner { get; init; }
    public required DateTimeOffset CreationTime { get; init; }
    public required DateTimeOffset ModificationTime { get; init; }
    public required GpoStatus Status { get; init; }
    public required GpoVersion Computer { get; init; }
    public required GpoVersion User { get; init; }
    public WmiFilterInfo? WmiFilter { get; init; }
    public required IReadOnlyList<GpoLink> Links { get; init; }
    public required IReadOnlyList<GpoTrustee> Permissions { get; init; }

    /// <summary>
    /// Set when the GPO's permissions could not be read. The GPO is still listed
    /// rather than dropped — a GPO we cannot fully inspect is exactly the one an
    /// admin needs to know exists.
    /// </summary>
    public string? PermissionError { get; init; }

    /// <summary>
    /// Security filtering: trustees that hold Apply and are not denied. These are
    /// the principals the GPO actually applies to.
    /// </summary>
    public IReadOnlyList<GpoTrustee> SecurityFiltering =>
        Permissions.Where(p => p.Permission == GpoPermission.Apply && !p.Denied).ToList();

    public bool IsLinked => Links.Count > 0;

    public bool HasVersionMismatch => !Computer.InSync || !User.InSync;
}

/// <summary>A point-in-time read of every GPO in the domain.</summary>
/// <param name="Warnings">
/// Non-fatal problems encountered while building the inventory: a container we
/// could not search, a gPLink entry we could not parse, a link pointing at a GPO
/// we did not find. Surfaced rather than swallowed — a partial read that looks
/// complete is the failure mode this tool exists to avoid.
/// </param>
public sealed record GpoInventory(
    string Domain,
    IReadOnlyList<GpoInfo> Gpos,
    DateTimeOffset RetrievedAt,
    IReadOnlyList<string> Warnings);
