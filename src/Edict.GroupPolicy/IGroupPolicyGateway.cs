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
}

/// <summary>What <c>Backup-GPO</c> produced.</summary>
public sealed record GpoBackupRecord(
    Guid BackupId,
    Guid GpoId,
    string GpoDisplayName,
    string Path,
    DateTimeOffset TakenAt);
