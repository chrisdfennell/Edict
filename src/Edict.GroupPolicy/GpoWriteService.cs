using Edict.Policy;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy;

public sealed class GpoWriteOptions
{
    public const string SectionName = "Writes";

    /// <summary>
    /// Where pre-write backups and working folders live. Each write gets its own
    /// subfolder, named for the GPO and the moment it was taken.
    /// </summary>
    public string WorkingDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Edict",
        "backups");
}

/// <summary>
/// A write that has been prepared and previewed but not applied.
/// </summary>
/// <remarks>
/// Holding the pre-write backup and the computed diff together is what makes the
/// preview honest: the changes shown are derived from the same seed that will be
/// imported, not from a separate read that might disagree with it.
/// </remarks>
public sealed record PendingPolicyWrite
{
    public required Guid GpoId { get; init; }
    public required string GpoDisplayName { get; init; }

    /// <summary>The mandatory pre-write backup. Also the restore point.</summary>
    public required GpoBackupRecord Backup { get; init; }

    /// <summary>Where that backup lives, and the seed every emitted folder is copied from.</summary>
    public required string SeedPath { get; init; }

    /// <summary>The complete desired contents of each hive, not a delta.</summary>
    public required IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Desired { get; init; }

    public required IReadOnlyList<PolicyChange> Changes { get; init; }

    /// <summary>
    /// Anything that makes this write unsafe to apply — a required value missing,
    /// two settings disagreeing, a policy no longer in the catalog. A write with
    /// problems is refused rather than partly applied.
    /// </summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>True when the GPO already matches what was asked for.</summary>
    public bool IsNoOp => Changes.Count == 0;

    public bool CanApply => Problems.Count == 0;
}

public sealed record PolicyWriteResult(
    Guid GpoId,
    string GpoDisplayName,
    GpoBackupRecord BackupBefore,
    IReadOnlyList<PolicyChange> Applied,
    DateTimeOffset AppliedAt);

/// <summary>
/// Raised when an import did not produce what was intended. Loud by design: a
/// half-applied policy that reports success is the outcome this project exists to
/// prevent.
/// </summary>
public sealed class PolicyVerificationException(string message, IReadOnlyList<PolicyChange> differences)
    : Exception(message)
{
    public IReadOnlyList<PolicyChange> Differences { get; } = differences;
}

/// <summary>
/// Orchestrates a write: back up, seed, mutate, import, verify.
/// </summary>
/// <remarks>
/// This is the whole of DECISIONS.md D1, D2 and D20 in one place, and it depends
/// only on <see cref="IGroupPolicyGateway"/>, so the sequence can be tested
/// against a fake domain.
///
/// Preparing and applying are separate calls because every write must be previewed
/// and confirmed. There is no method that does both.
/// </remarks>
public sealed class GpoWriteService
{
    private readonly IGroupPolicyGateway _gateway;
    private readonly IGpoHistory _history;
    private readonly IBackupCatalog _backups;
    private readonly GpoWriteOptions _options;
    private readonly ILogger<GpoWriteService> _logger;
    private readonly TimeProvider _time;

    public GpoWriteService(
        IGroupPolicyGateway gateway,
        IGpoHistory history,
        IBackupCatalog backups,
        IOptions<GpoWriteOptions> options,
        ILogger<GpoWriteService> logger,
        TimeProvider time)
    {
        _gateway = gateway;
        _history = history;
        _backups = backups;
        _options = options.Value;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Backs the GPO up and works out what would change. Nothing is written to the
    /// domain beyond the backup itself.
    /// </summary>
    public async Task<PendingPolicyWrite> PrepareAsync(
        Guid gpoId,
        string gpoDisplayName,
        IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> desired,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(desired);

        var seedPath = CreateWorkingFolder(gpoDisplayName, "before");

        var backup = await _gateway
            .BackupGpoAsync(gpoId, seedPath, $"Edict pre-write backup of '{gpoDisplayName}'", cancellationToken)
            .ConfigureAwait(false);

        await IndexAsync(backup, gpoId, gpoDisplayName, seedPath, "before", cancellationToken)
            .ConfigureAwait(false);

        var seed = GpoBackupFolder.Open(seedPath, backup.BackupId);

        var changes = new List<PolicyChange>();

        foreach (var hive in AllHives)
        {
            var before = seed.ReadRegistry(hive);
            var after = desired.TryGetValue(hive, out var wanted) ? wanted : before;

            changes.AddRange(RegistryPolDiff.Compare(before, after, hive));
        }

        _logger.LogInformation(
            "Prepared a write to '{DisplayName}': {ChangeCount} change(s), backup {BackupId} at {Path}",
            gpoDisplayName,
            changes.Count,
            backup.BackupId,
            seedPath);

        return new PendingPolicyWrite
        {
            GpoId = gpoId,
            GpoDisplayName = gpoDisplayName,
            Backup = backup,
            SeedPath = seedPath,
            Desired = desired,
            Changes = changes,
        };
    }

    /// <summary>
    /// Prepares a write that puts a GPO back to what a previous backup holds.
    /// </summary>
    /// <remarks>
    /// Restoring is not a separate write path. The contents of the old backup
    /// become the desired state and everything else is the ordinary sequence: a
    /// fresh backup of what is there now, a diff to preview, then the same import
    /// (D1). So a restore is itself undoable, and a restore that goes wrong leaves
    /// a restore point of its own.
    ///
    /// Only Administrative Templates are put back, because that is all Edict reads
    /// and writes. A GPO carrying security settings or preferences keeps them: the
    /// import declares only registry.pol (D22), so the other extensions are not
    /// touched. That is a smaller promise than GPMC's Restore-GPO makes, and it is
    /// the honest one for what this tool understands.
    /// </remarks>
    public async Task<PendingPolicyWrite> PrepareRestoreAsync(
        RestorePoint point,
        string gpoDisplayName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(point);

        GpoBackupFolder source;

        try
        {
            source = GpoBackupFolder.Open(point.Path, point.BackupId);
            source.Validate();
        }
        catch (GpoBackupException ex)
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown,
                $"The backup at '{point.Path}' cannot be read, so it cannot be restored from.",
                ex.Message,
                ex);
        }

        var desired = AllHives.ToDictionary(
            hive => hive,
            hive => source.ReadRegistry(hive));

        _logger.LogWarning(
            "Preparing to restore '{DisplayName}' to the backup taken at {TakenAt} from {Path}",
            gpoDisplayName,
            point.TakenAt,
            point.Path);

        return await PrepareAsync(point.GpoId, gpoDisplayName, desired, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Records that a working folder holds a restorable copy of a GPO.
    /// </summary>
    /// <remarks>
    /// The metadata goes in the working folder, beside the backup rather than
    /// inside it, so nothing Edict writes can end up in what gets imported.
    /// </remarks>
    private async Task IndexAsync(
        GpoBackupRecord backup,
        Guid gpoId,
        string gpoDisplayName,
        string workingFolder,
        string purpose,
        CancellationToken cancellationToken) =>
        await _backups.WriteAsync(
            new RestorePoint(
                gpoId,
                gpoDisplayName,
                backup.BackupId,
                workingFolder,
                backup.TakenAt,
                purpose,
                CurrentActor(),
                Note: null),
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Prepares a write from a change set, which needs the GPO's current contents
    /// before the desired state can be composed — an import replaces rather than
    /// merges, so the desired state is the whole of what the GPO should contain.
    /// </summary>
    public async Task<PendingPolicyWrite> PrepareChangeSetAsync(
        Guid gpoId,
        string gpoDisplayName,
        PolicyChangeSet changeSet,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changeSet);

        var seedPath = CreateWorkingFolder(gpoDisplayName, "before");

        var backup = await _gateway
            .BackupGpoAsync(gpoId, seedPath, $"Edict pre-write backup of '{gpoDisplayName}'", cancellationToken)
            .ConfigureAwait(false);

        await IndexAsync(backup, gpoId, gpoDisplayName, seedPath, "before", cancellationToken)
            .ConfigureAwait(false);

        var seed = GpoBackupFolder.Open(seedPath, backup.BackupId);

        var current = AllHives.ToDictionary(
            hive => hive,
            hive => seed.ReadRegistry(hive));

        // The brief requires the pre-write backup to be committed. This records the
        // state it captured, so the history has a baseline to diff the change
        // against even the first time Edict touches a GPO.
        await _history.RecordAsync(
            new GpoHistoryEntry(
                gpoId,
                gpoDisplayName,
                current,
                $"Before: {gpoDisplayName}{Environment.NewLine}{Environment.NewLine}" +
                $"Backed up to {seedPath}",
                CurrentActor()),
            cancellationToken).ConfigureAwait(false);

        var plan = changeSet.Plan(current);

        var changes = new List<PolicyChange>();

        foreach (var (hive, after) in plan.Desired)
        {
            changes.AddRange(RegistryPolDiff.Compare(current[hive], after, hive));
        }

        _logger.LogInformation(
            "Prepared a change set of {SettingCount} setting(s) against '{DisplayName}': " +
            "{ChangeCount} change(s), {ProblemCount} problem(s), backup {BackupId}",
            changeSet.Count,
            gpoDisplayName,
            changes.Count,
            plan.Problems.Count,
            backup.BackupId);

        return new PendingPolicyWrite
        {
            GpoId = gpoId,
            GpoDisplayName = gpoDisplayName,
            Backup = backup,
            SeedPath = seedPath,
            Desired = plan.Desired,
            Changes = changes,
            Problems = plan.Problems,
        };
    }

    /// <summary>
    /// Creates an empty, unlinked GPO and prepares a change set against it.
    /// </summary>
    public async Task<PendingPolicyWrite> PrepareNewFromChangeSetAsync(
        string displayName,
        PolicyChangeSet changeSet,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        var created = await _gateway
            .CreateGpoAsync(displayName, comment ?? "Created by Edict.", cancellationToken)
            .ConfigureAwait(false);

        try
        {
            return await PrepareChangeSetAsync(created.Id, created.DisplayName, changeSet, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await TryRemoveAsync(created.Id, displayName).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Creates an empty, unlinked GPO and prepares a write against it.
    /// </summary>
    /// <remarks>
    /// Two steps rather than one, because we never author a backup folder from
    /// scratch (D20). The GPO exists but configures nothing and is linked nowhere
    /// in between, so it applies to nothing even if the write is then abandoned.
    /// </remarks>
    public async Task<PendingPolicyWrite> PrepareNewAsync(
        string displayName,
        IReadOnlyDictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> desired,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        var created = await _gateway
            .CreateGpoAsync(displayName, comment ?? "Created by Edict.", cancellationToken)
            .ConfigureAwait(false);

        try
        {
            return await PrepareAsync(created.Id, created.DisplayName, desired, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // The GPO is unlinked and empty, so leaving it would be harmless but
            // untidy. Removing it keeps a failed create from accumulating clutter.
            await TryRemoveAsync(created.Id, displayName).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Applies a prepared write, then reads the result back and checks it matches.
    /// </summary>
    public async Task<PolicyWriteResult> ApplyAsync(
        PendingPolicyWrite pending,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);

        if (!pending.CanApply)
        {
            throw new InvalidOperationException(
                $"'{pending.GpoDisplayName}' cannot be written because the change set has " +
                $"{pending.Problems.Count} unresolved problem(s): " +
                string.Join("; ", pending.Problems));
        }

        if (pending.IsNoOp)
        {
            _logger.LogInformation(
                "'{DisplayName}' already matches what was asked for; nothing to import.",
                pending.GpoDisplayName);

            return new PolicyWriteResult(
                pending.GpoId,
                pending.GpoDisplayName,
                pending.Backup,
                [],
                _time.GetUtcNow());
        }

        // Seed from the pre-write backup and change only what we understand. Every
        // other payload is carried through byte for byte, which is what makes it
        // safe for import to replace the target wholesale (D2, D20).
        var emitPath = CreateWorkingFolder(pending.GpoDisplayName, "emit");

        var seed = GpoBackupFolder.Open(pending.SeedPath, pending.Backup.BackupId);
        var emitted = seed.CopyTo(emitPath);

        foreach (var (hive, entries) in pending.Desired)
        {
            emitted.WriteRegistry(hive, entries);
        }

        // Would throw if the copy lost the manifest or Backup.xml.
        emitted.Validate();

        await _gateway
            .ImportGpoAsync(emitted.BackupId, emitted.RootPath, pending.GpoDisplayName, cancellationToken)
            .ConfigureAwait(false);

        await VerifyAsync(pending, cancellationToken).ConfigureAwait(false);

        await _history.RecordAsync(
            new GpoHistoryEntry(
                pending.GpoId,
                pending.GpoDisplayName,
                pending.Desired,
                BuildCommitMessage(pending),
                CurrentActor()),
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Applied {ChangeCount} change(s) to '{DisplayName}' and verified the result.",
            pending.Changes.Count,
            pending.GpoDisplayName);

        return new PolicyWriteResult(
            pending.GpoId,
            pending.GpoDisplayName,
            pending.Backup,
            pending.Changes,
            _time.GetUtcNow());
    }

    /// <summary>
    /// Reads the GPO back through the same path it was written and compares it to
    /// what was intended.
    /// </summary>
    private async Task VerifyAsync(PendingPolicyWrite pending, CancellationToken cancellationToken)
    {
        var verifyPath = CreateWorkingFolder(pending.GpoDisplayName, "after");

        var backup = await _gateway
            .BackupGpoAsync(pending.GpoId, verifyPath, "Edict verification read-back", cancellationToken)
            .ConfigureAwait(false);

        var actual = GpoBackupFolder.Open(verifyPath, backup.BackupId);

        var differences = new List<PolicyChange>();

        foreach (var (hive, expected) in pending.Desired)
        {
            differences.AddRange(RegistryPolDiff.Compare(actual.ReadRegistry(hive), expected, hive));
        }

        if (differences.Count == 0)
        {
            return;
        }

        _logger.LogError(
            "Verification of '{DisplayName}' failed with {Count} difference(s). The pre-write backup " +
            "is at {BackupPath}.",
            pending.GpoDisplayName,
            differences.Count,
            pending.SeedPath);

        throw new PolicyVerificationException(
            $"'{pending.GpoDisplayName}' does not match what was intended after the import. " +
            $"{differences.Count} difference(s) remain. The GPO may be partly changed. " +
            $"The pre-write backup is at '{pending.SeedPath}' and can be restored.",
            differences);
    }

    /// <summary>
    /// Removes a GPO created moments ago whose write could not be prepared. It is
    /// unlinked and empty, so leaving it would be harmless but untidy.
    /// </summary>
    private async Task TryRemoveAsync(Guid gpoId, string displayName)
    {
        _logger.LogWarning(
            "Preparing the write failed; removing the empty GPO '{DisplayName}' just created.",
            displayName);

        try
        {
            await _gateway.DeleteGpoAsync(gpoId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _logger.LogError(
                failure,
                "Could not remove '{DisplayName}' ({Id}). It is unlinked and empty, so it applies " +
                "to nothing, but it should be deleted by hand.",
                displayName,
                gpoId);
        }
    }

    private static string CurrentActor() => EdictActor.Current();

    private static string BuildCommitMessage(PendingPolicyWrite pending)
    {
        var summary = new System.Text.StringBuilder();

        summary
            .Append(pending.GpoDisplayName)
            .Append(": ")
            .Append(pending.Changes.Count)
            .AppendLine(" change(s)")
            .AppendLine();

        foreach (var change in pending.Changes.Take(50))
        {
            summary.Append("  ").AppendLine(change.Describe());
        }

        if (pending.Changes.Count > 50)
        {
            summary.Append("  … and ").Append(pending.Changes.Count - 50).AppendLine(" more");
        }

        summary
            .AppendLine()
            .Append("Backed up to ")
            .AppendLine(pending.SeedPath);

        return summary.ToString();
    }

    private static readonly PolicyHive[] AllHives = [PolicyHive.Machine, PolicyHive.User];

    private string CreateWorkingFolder(string gpoDisplayName, string purpose)
    {
        var stamp = _time.GetUtcNow().ToString("yyyyMMdd-HHmmss-fff");
        var safeName = string.Concat(gpoDisplayName.Split(Path.GetInvalidFileNameChars()));

        if (safeName.Length > 60)
        {
            safeName = safeName[..60];
        }

        var path = Path.Combine(_options.WorkingDirectory, $"{stamp}-{safeName}-{purpose}");

        Directory.CreateDirectory(path);

        return path;
    }
}
