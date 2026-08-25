using Edict.GroupPolicy.Models;

namespace Edict.GroupPolicy;

/// <summary>
/// The single seam between Edict and Group Policy. Everything that talks to the
/// domain goes through here so it can be faked in tests, and so that every
/// PowerShell invocation lives in one project.
/// </summary>
/// <remarks>
/// The write operations are deliberately primitive — back up, create, import,
/// delete. They do not know about diffs, previews or verification; that
/// orchestration lives in <see cref="GpoWriteService"/>, which can then be tested
/// against a fake gateway without a domain.
///
/// There is no method here that edits a GPO's contents in place. The only way to
/// change what a GPO configures is to import a backup folder, which is what
/// DECISIONS.md D1 requires.
/// </remarks>
public interface IGroupPolicyGateway
{
    /// <summary>Reads every GPO in the domain along with its links and permissions.</summary>
    Task<GpoInventory> GetInventoryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Backs a GPO up into <paramref name="path"/>, which must be an existing folder.
    /// </summary>
    Task<GpoBackupRecord> BackupGpoAsync(
        Guid gpoId,
        string path,
        string? comment = null,
        CancellationToken cancellationToken = default);

    /// <summary>Creates an empty, unlinked GPO.</summary>
    Task<GpoInfo> CreateGpoAsync(
        string displayName,
        string? comment = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Imports a backup into an existing GPO, replacing its settings. See
    /// DECISIONS.md D2 — this does not merge.
    /// </summary>
    Task ImportGpoAsync(
        Guid backupId,
        string path,
        string targetDisplayName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a GPO. Used to clean up after a create that could not be completed;
    /// not offered as an operator-facing action in this slice.
    /// </summary>
    Task DeleteGpoAsync(Guid gpoId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every container a GPO can be linked to, including those with no links yet.
    /// </summary>
    Task<IReadOnlyList<ScopeOfManagement>> GetScopesOfManagementAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Links a GPO to a container, which is what makes it start applying.
    /// </summary>
    /// <remarks>
    /// Links live on the container's gPLink attribute, not in the GPO, so this is
    /// not part of the backup-and-import path and has no diff to preview
    /// (DECISIONS.md D3). The caller confirms explicitly instead.
    ///
    /// Link order is deliberately not exposed: whether the first or last entry in
    /// gPLink wins is still unverified (D8), and offering to set something we might
    /// have backwards would be worse than not offering it. A new link is appended.
    /// </remarks>
    Task LinkGpoAsync(
        Guid gpoId,
        string targetDistinguishedName,
        bool linkEnabled = true,
        bool enforced = false,
        CancellationToken cancellationToken = default);

    /// <summary>Changes an existing link's enabled or enforced state.</summary>
    Task UpdateGpoLinkAsync(
        Guid gpoId,
        string targetDistinguishedName,
        bool linkEnabled,
        bool enforced,
        CancellationToken cancellationToken = default);

    /// <summary>Removes a link, so the GPO stops applying at that container.</summary>
    Task UnlinkGpoAsync(
        Guid gpoId,
        string targetDistinguishedName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Every WMI filter defined in the domain, whether or not any GPO uses it.
    /// </summary>
    /// <remarks>
    /// Edict assigns existing filters; it does not author them. Writing a WQL query
    /// that silently matches nothing is its own class of mistake, and GPMC's editor
    /// is adequate for the rare occasions one is created.
    /// </remarks>
    Task<IReadOnlyList<Models.WmiFilterDefinition>> GetWmiFiltersAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Assigns a WMI filter to a GPO, or clears it when <paramref name="filterId"/>
    /// is null. Returns the filter's name as read back, or null for none.
    /// </summary>
    /// <remarks>
    /// A WMI filter narrows where an already-linked GPO applies, so this changes
    /// what the GPO does without touching its settings. Like a link and like
    /// security filtering it is outside the backup-and-import path (D25).
    /// </remarks>
    Task<string?> SetWmiFilterAsync(
        Guid gpoId,
        Guid? filterId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds users, groups and computers by name, for choosing who a GPO applies to.
    /// </summary>
    Task<PrincipalSearchResult> FindPrincipalsAsync(
        string term,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets one trustee's permission on a GPO, and returns the permissions as the
    /// directory reports them afterwards rather than as they were requested.
    /// </summary>
    /// <remarks>
    /// Security filtering is a permission, not part of the GPO's contents, so like
    /// a link this is outside the backup-and-import path and has no diff to preview
    /// (D25). It is a single primitive because all three cases are the same call:
    /// <see cref="GpoPermissionLevel.Apply"/> puts a trustee into security
    /// filtering, <see cref="GpoPermissionLevel.Read"/> takes them out but leaves
    /// them able to read the GPO, and <see cref="GpoPermissionLevel.None"/> removes
    /// them entirely.
    /// </remarks>
    Task<GpoPermissionResult> SetGpoPermissionAsync(
        Guid gpoId,
        string trusteeName,
        Models.TrusteeType trusteeType,
        GpoPermissionLevel level,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The permission levels Set-GPPermission understands, of the ones Edict offers.
/// </summary>
public enum GpoPermissionLevel
{
    /// <summary>No permissions at all: the trustee is removed from the GPO.</summary>
    None,

    /// <summary>Read, but not apply. A trustee at this level is not in security filtering.</summary>
    Read,

    /// <summary>Read and apply. This is what security filtering means.</summary>
    Apply,
}

/// <summary>A user, group or computer that could be given a permission on a GPO.</summary>
public sealed record DirectoryPrincipal(
    string Name,
    string? AccountName,
    string? DistinguishedName,
    string? Sid,
    Models.TrusteeType Type,
    bool IsWellKnown);

/// <param name="Truncated">
/// True when the directory had more matches than were returned. Shown to the
/// operator, because a picker that quietly hides the account someone is looking
/// for is worse than one that admits it.
/// </param>
public sealed record PrincipalSearchResult(
    IReadOnlyList<DirectoryPrincipal> Principals,
    bool Truncated);

/// <param name="Permissions">The GPO's permissions as read back after the change.</param>
/// <param name="ReadBackError">
/// Set when the change succeeded but the permissions could not be read back. The
/// change still happened; only the confirmation is missing.
/// </param>
public sealed record GpoPermissionResult(
    IReadOnlyList<Models.GpoTrustee> Permissions,
    string? ReadBackError);

/// <summary>A container a GPO can be linked to.</summary>
public sealed record ScopeOfManagement(
    string DistinguishedName,
    string Name,
    string Path,
    Models.SomType Type,
    bool BlocksInheritance,
    IReadOnlyList<Guid> LinkedGpoIds);

/// <summary>What <c>Backup-GPO</c> produced.</summary>
public sealed record GpoBackupRecord(
    Guid BackupId,
    Guid GpoId,
    string GpoDisplayName,
    string Path,
    DateTimeOffset TakenAt);
