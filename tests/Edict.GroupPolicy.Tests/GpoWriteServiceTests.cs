using Edict.GroupPolicy;
using Edict.Policy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.Tests;

public sealed class GpoWriteServiceTests : IDisposable
{
    private const string Key = @"Software\Policies\Edict";

    private readonly string _workingDirectory = Path.Combine(
        Path.GetTempPath(), $"edict-write-test-{Guid.NewGuid():N}");

    private readonly FakeGroupPolicyGateway _domain = new();
    private readonly RecordingHistory _history = new();
    private readonly GpoWriteService _service;

    private BackupCatalog Backups() => new(
        Options.Create(new GpoWriteOptions { WorkingDirectory = _workingDirectory }),
        NullLogger<BackupCatalog>.Instance);

    public GpoWriteServiceTests()
    {
        _service = new GpoWriteService(
            _domain,
            _history,
            Backups(),
            Options.Create(new GpoWriteOptions { WorkingDirectory = _workingDirectory }),
            NullLogger<GpoWriteService>.Instance,
            TimeProvider.System);
    }

    public void Dispose()
    {
        _domain.Dispose();

        try
        {
            if (Directory.Exists(_workingDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(_workingDirectory, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_workingDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static RegistryPolEntry Setting(string name, uint value = 1) =>
        RegistryPolEntry.Dword(Key, name, value);

    private static Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>> Machine(
        params RegistryPolEntry[] entries) =>
        new() { [PolicyHive.Machine] = entries };

    // --- Preview --------------------------------------------------------------

    [Fact]
    public async Task Preparing_backs_the_gpo_up_before_anything_else()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A"), Setting("B", 2)));

        // The pre-write backup is mandatory and is also the restore point (D2/D3).
        Assert.Equal(["Backup(" + id + ")"], _domain.Calls);
        Assert.True(Directory.Exists(pending.SeedPath));
        Assert.NotEqual(Guid.Empty, pending.Backup.BackupId);
    }

    [Fact]
    public async Task Preparing_does_not_change_the_gpo()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        await _service.PrepareAsync(id, "Target", Machine(Setting("B", 9)));

        Assert.Equal(["A"], _domain.SettingsOf(id, PolicyHive.Machine).Select(e => e.ValueName));
        Assert.DoesNotContain(_domain.Calls, c => c.StartsWith("Import", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Preview_reports_what_would_change()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("Keep"), Setting("Change", 1), Setting("Drop")]);

        var pending = await _service.PrepareAsync(
            id, "Target", Machine(Setting("Keep"), Setting("Change", 2), Setting("Add")));

        Assert.Equal(3, pending.Changes.Count);
        Assert.Equal(PolicyChangeKind.Added, pending.Changes.Single(c => c.ValueName == "Add").Kind);
        Assert.Equal(PolicyChangeKind.Changed, pending.Changes.Single(c => c.ValueName == "Change").Kind);
        Assert.Equal(PolicyChangeKind.Removed, pending.Changes.Single(c => c.ValueName == "Drop").Kind);
        Assert.False(pending.IsNoOp);
    }

    [Fact]
    public async Task A_write_that_changes_nothing_is_recognised()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A")));

        Assert.True(pending.IsNoOp);
        Assert.Empty(pending.Changes);
    }

    [Fact]
    public async Task A_hive_left_out_of_the_request_is_left_alone()
    {
        // Desired is the complete contents of the hives it names. A hive it does not
        // name must not be treated as "make it empty".
        var id = _domain.AddGpo("Target", machine: [Setting("M")], user: [Setting("U")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("M"), Setting("M2", 2)));

        Assert.DoesNotContain(pending.Changes, c => c.Hive == PolicyHive.User);
    }

    // --- Applying -------------------------------------------------------------

    [Fact]
    public async Task Applying_writes_the_requested_settings()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A"), Setting("B", 2)));
        var result = await _service.ApplyAsync(pending);

        Assert.Equal(
            ["A", "B"],
            _domain.SettingsOf(id, PolicyHive.Machine).Select(e => e.ValueName).Order());

        Assert.Equal(pending.Changes.Count, result.Applied.Count);
        Assert.Equal(pending.Backup.BackupId, result.BackupBefore.BackupId);
    }

    [Fact]
    public async Task Applying_removes_settings_left_out_of_the_desired_state()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("Keep"), Setting("Drop")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("Keep")));
        await _service.ApplyAsync(pending);

        Assert.Equal(["Keep"], _domain.SettingsOf(id, PolicyHive.Machine).Select(e => e.ValueName));
    }

    [Fact]
    public async Task A_payload_edict_does_not_understand_survives_the_write()
    {
        // The whole reason for seeding from a real backup. Import replaces the
        // target wholesale, so anything not carried through the seed is destroyed.
        // Here that stands in for security settings in GptTmpl.inf.
        var id = _domain.AddGpo(
            "Target", machine: [Setting("A")], foreignPayload: "[System Access]\nMinimumPasswordLength = 14");

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A"), Setting("B", 2)));
        await _service.ApplyAsync(pending);

        Assert.Equal(
            "[System Access]\nMinimumPasswordLength = 14",
            _domain.ForeignPayloadOf(id));
    }

    [Fact]
    public async Task Applying_a_no_op_does_not_import_at_all()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A")));
        var result = await _service.ApplyAsync(pending);

        Assert.Empty(result.Applied);
        Assert.DoesNotContain(_domain.Calls, c => c.StartsWith("Import", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Applying_touches_both_hives_when_both_are_requested()
    {
        var id = _domain.AddGpo("Target");

        var desired = new Dictionary<PolicyHive, IReadOnlyList<RegistryPolEntry>>
        {
            [PolicyHive.Machine] = [Setting("M")],
            [PolicyHive.User] = [Setting("U")],
        };

        await _service.ApplyAsync(await _service.PrepareAsync(id, "Target", desired));

        Assert.Equal(["M"], _domain.SettingsOf(id, PolicyHive.Machine).Select(e => e.ValueName));
        Assert.Equal(["U"], _domain.SettingsOf(id, PolicyHive.User).Select(e => e.ValueName));
    }

    [Fact]
    public async Task The_sequence_is_backup_then_import_then_read_back()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        await _service.ApplyAsync(
            await _service.PrepareAsync(id, "Target", Machine(Setting("B", 2))));

        Assert.Equal(3, _domain.Calls.Count);
        Assert.StartsWith("Backup", _domain.Calls[0], StringComparison.Ordinal);
        Assert.StartsWith("Import", _domain.Calls[1], StringComparison.Ordinal);
        Assert.StartsWith("Backup", _domain.Calls[2], StringComparison.Ordinal);
    }

    // --- Verification ---------------------------------------------------------

    [Fact]
    public async Task An_import_that_lost_a_setting_fails_loudly()
    {
        var id = _domain.AddGpo("Target");

        var pending = await _service.PrepareAsync(
            id, "Target", Machine(Setting("A"), Setting("B", 2)));

        // Simulate an import that silently applied only part of the change.
        _domain.CorruptImport = entries => entries.Take(1).ToList();

        var ex = await Assert.ThrowsAsync<PolicyVerificationException>(
            () => _service.ApplyAsync(pending));

        Assert.Contains("does not match", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(ex.Differences);

        // The operator is told where the restore point is.
        Assert.Contains(pending.SeedPath, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_import_that_changed_a_value_fails_verification()
    {
        var id = _domain.AddGpo("Target");

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A", 1)));

        _domain.CorruptImport = entries =>
            entries.Select(e => RegistryPolEntry.Dword(Key, e.ValueName, 99)).ToList();

        var ex = await Assert.ThrowsAsync<PolicyVerificationException>(
            () => _service.ApplyAsync(pending));

        var difference = Assert.Single(ex.Differences);
        Assert.Equal(PolicyChangeKind.Changed, difference.Kind);
    }

    // --- History --------------------------------------------------------------

    [Fact]
    public async Task The_state_before_a_change_is_recorded()
    {
        // The brief requires the pre-write backup to be committed, so the history
        // must have a baseline even the first time a GPO is touched.
        var id = _domain.AddGpo("Target", machine: [Setting("Existing")]);

        var set = new PolicyChangeSet();
        await _service.PrepareChangeSetAsync(id, "Target", set);

        var recorded = Assert.Single(_history.Entries);

        Assert.Equal(id, recorded.GpoId);
        Assert.StartsWith("Before:", recorded.Summary, StringComparison.Ordinal);
        Assert.Contains(
            recorded.Contents[PolicyHive.Machine],
            e => e.ValueName == "Existing");
    }

    [Fact]
    public async Task The_state_after_a_change_is_recorded_with_what_changed()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A"), Setting("B", 2)));
        await _service.ApplyAsync(pending);

        var recorded = _history.Entries.Last();

        Assert.Contains("1 change(s)", recorded.Summary, StringComparison.Ordinal);
        Assert.Contains("+ ", recorded.Summary, StringComparison.Ordinal);
        Assert.Contains(pending.SeedPath, recorded.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_verification_records_no_after_state()
    {
        // Recording a state the GPO is not actually in would make the history lie.
        var id = _domain.AddGpo("Target");

        var pending = await _service.PrepareAsync(id, "Target", Machine(Setting("A"), Setting("B", 2)));

        _domain.CorruptImport = entries => entries.Take(1).ToList();

        await Assert.ThrowsAsync<PolicyVerificationException>(() => _service.ApplyAsync(pending));

        Assert.DoesNotContain(_history.Entries, e => e.Summary.Contains("change(s)", StringComparison.Ordinal));
    }

    // --- Creating -------------------------------------------------------------

    [Fact]
    public async Task Creating_makes_an_empty_gpo_then_prepares_a_write_against_it()
    {
        var pending = await _service.PrepareNewAsync("Brand New", Machine(Setting("A")));

        Assert.Equal("Brand New", pending.GpoDisplayName);
        Assert.True(_domain.Exists(pending.GpoId));

        // Created empty first, so it configures nothing until the write is applied.
        Assert.StartsWith("Create(", _domain.Calls[0], StringComparison.Ordinal);
        Assert.Empty(_domain.SettingsOf(pending.GpoId, PolicyHive.Machine));

        var change = Assert.Single(pending.Changes);
        Assert.Equal(PolicyChangeKind.Added, change.Kind);
    }

    [Fact]
    public async Task Creating_then_applying_produces_the_requested_gpo()
    {
        var pending = await _service.PrepareNewAsync("Brand New", Machine(Setting("A"), Setting("B", 2)));
        await _service.ApplyAsync(pending);

        Assert.Equal(
            ["A", "B"],
            _domain.SettingsOf(pending.GpoId, PolicyHive.Machine).Select(e => e.ValueName).Order());
    }

    [Fact]
    public async Task A_create_that_cannot_be_prepared_removes_the_empty_gpo()
    {
        // Nothing should be left behind by a create that could not be completed.
        var failing = new FailingBackupGateway();

        var service = new GpoWriteService(
            failing,
            _history,
            Backups(),
            Options.Create(new GpoWriteOptions { WorkingDirectory = _workingDirectory }),
            NullLogger<GpoWriteService>.Instance,
            TimeProvider.System);

        await Assert.ThrowsAsync<GroupPolicyException>(
            () => service.PrepareNewAsync("Doomed", Machine(Setting("A"))));

        Assert.True(failing.Deleted, "The empty GPO was not cleaned up.");
    }

    /// <summary>
    /// Captures what would have been committed, without needing a git repository.
    /// </summary>
    private sealed class RecordingHistory : IGpoHistory
    {
        public List<GpoHistoryEntry> Entries { get; } = [];

        public Task<string?> RecordAsync(GpoHistoryEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.FromResult<string?>("0000000");
        }
    }


    // --- Restore --------------------------------------------------------------
    //
    // The mandatory pre-write backup is only a safety net if something can put it
    // back. These prove the round trip against the fake domain, which replaces
    // rather than merges on import exactly as the real one does (D2).

    [Fact]
    public async Task Every_write_leaves_a_restore_point()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        await _service.ApplyAsync(
            await _service.PrepareAsync(id, "Target", Machine(Setting("A"), Setting("B", 2))));

        var point = Assert.Single(await Backups().ForGpoAsync(id));

        Assert.Equal(id, point.GpoId);
        Assert.Equal("Target", point.GpoDisplayName);
        Assert.Equal("before", point.Purpose);
    }

    [Fact]
    public async Task Restore_points_are_newest_first_and_per_gpo()
    {
        var target = _domain.AddGpo("Target", machine: [Setting("A")]);
        var other = _domain.AddGpo("Other", machine: [Setting("A")]);

        await _service.ApplyAsync(await _service.PrepareAsync(target, "Target", Machine(Setting("A", 2))));
        await _service.ApplyAsync(await _service.PrepareAsync(target, "Target", Machine(Setting("A", 3))));
        await _service.ApplyAsync(await _service.PrepareAsync(other, "Other", Machine(Setting("A", 9))));

        var points = await Backups().ForGpoAsync(target);

        Assert.Equal(2, points.Count);
        Assert.True(points[0].TakenAt >= points[1].TakenAt);
        Assert.All(points, p => Assert.Equal(target, p.GpoId));
    }

    [Fact]
    public async Task A_restore_puts_back_what_the_backup_held()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("Wanted", 1)]);

        // The mistake.
        await _service.ApplyAsync(
            await _service.PrepareAsync(id, "Target", Machine(Setting("Wanted", 99))));

        Assert.Equal(99u, Value(id, "Wanted"));

        var point = (await Backups().ForGpoAsync(id))[0];
        var pending = await _service.PrepareRestoreAsync(point, "Target");

        Assert.Equal(PolicyChangeKind.Changed, Assert.Single(pending.Changes).Kind);

        await _service.ApplyAsync(pending);

        Assert.Equal(1u, Value(id, "Wanted"));
    }

    [Fact]
    public async Task A_restore_is_itself_undoable()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("Wanted", 1)]);

        await _service.ApplyAsync(
            await _service.PrepareAsync(id, "Target", Machine(Setting("Wanted", 99))));

        var before = await Backups().ForGpoAsync(id);
        await _service.ApplyAsync(await _service.PrepareRestoreAsync(before[0], "Target"));

        // Restoring takes its own backup first, so the state it replaced can be put
        // back in turn. A restore chosen by mistake is not a dead end.
        var after = await Backups().ForGpoAsync(id);
        Assert.Equal(before.Count + 1, after.Count);

        await _service.ApplyAsync(await _service.PrepareRestoreAsync(after[0], "Target"));

        Assert.Equal(99u, Value(id, "Wanted"));
    }

    [Fact]
    public async Task Restoring_leaves_settings_the_backup_never_had_alone()
    {
        // A GPO's user half is untouched by a machine-only backup, and the restore
        // must not read that as "make it empty".
        var id = _domain.AddGpo("Target", machine: [Setting("M")], user: [Setting("U")]);

        await _service.ApplyAsync(
            await _service.PrepareAsync(id, "Target", Machine(Setting("M", 5))));

        var point = (await Backups().ForGpoAsync(id))[0];
        await _service.ApplyAsync(await _service.PrepareRestoreAsync(point, "Target"));

        Assert.Equal(["U"], _domain.SettingsOf(id, PolicyHive.User).Select(e => e.ValueName));
    }

    [Fact]
    public async Task Restoring_from_a_backup_that_has_gone_says_so()
    {
        var id = _domain.AddGpo("Target", machine: [Setting("A")]);

        await _service.ApplyAsync(
            await _service.PrepareAsync(id, "Target", Machine(Setting("A", 2))));

        var point = (await Backups().ForGpoAsync(id))[0];

        Directory.Delete(point.Path, recursive: true);

        // Better a clear failure than an import of nothing, which would empty the
        // GPO while reporting success.
        var ex = await Assert.ThrowsAsync<GroupPolicyException>(
            () => _service.PrepareRestoreAsync(point, "Target"));

        Assert.Contains("cannot be read", ex.Message);
    }

    private uint Value(Guid gpoId, string valueName) =>
        BitConverter.ToUInt32(
            _domain.SettingsOf(gpoId, PolicyHive.Machine).Single(e => e.ValueName == valueName).Data);

    private sealed class FailingBackupGateway : IGroupPolicyGateway
    {
        public bool Deleted { get; private set; }

        public Task<Models.GpoInventory> GetInventoryAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<GpoBackupRecord> BackupGpoAsync(
            Guid gpoId, string path, string? comment = null, CancellationToken cancellationToken = default) =>
            throw new GroupPolicyException(GroupPolicyErrorCategory.AccessDenied, "no.");

        public Task<Models.GpoInfo> CreateGpoAsync(
            string displayName, string? comment = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Models.GpoInfo
            {
                Id = Guid.NewGuid(),
                DisplayName = displayName,
                Domain = "fake.test",
                CreationTime = DateTimeOffset.UnixEpoch,
                ModificationTime = DateTimeOffset.UnixEpoch,
                Status = Models.GpoStatus.AllSettingsEnabled,
                Computer = new Models.GpoVersion(0, 0),
                User = new Models.GpoVersion(0, 0),
                Links = [],
                Permissions = [],
            });

        public Task ImportGpoAsync(
            Guid backupId, string path, string targetDisplayName, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task DeleteGpoAsync(Guid gpoId, CancellationToken cancellationToken = default)
        {
            Deleted = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ScopeOfManagement>> GetScopesOfManagementAsync(
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task LinkGpoAsync(
            Guid gpoId, string targetDistinguishedName, bool linkEnabled = true, bool enforced = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task UpdateGpoLinkAsync(
            Guid gpoId, string targetDistinguishedName, bool linkEnabled, bool enforced,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task UnlinkGpoAsync(
            Guid gpoId, string targetDistinguishedName,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Models.WmiFilterDefinition>> GetWmiFiltersAsync(
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<string?> SetWmiFilterAsync(
            Guid gpoId, Guid? filterId,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PrincipalSearchResult> FindPrincipalsAsync(
            string term, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<GpoPermissionResult> SetGpoPermissionAsync(
            Guid gpoId, string trusteeName, Models.TrusteeType trusteeType, GpoPermissionLevel level,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
