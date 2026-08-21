using Edict.GroupPolicy;
using Edict.GroupPolicy.Models;
using Edict.Policy;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// An in-memory domain that behaves like the real one in the ways that matter.
/// </summary>
/// <remarks>
/// It writes genuine backup folders to disk — hidden manifest and all — and
/// <see cref="ImportGpoAsync"/> <em>replaces</em> the target's settings rather
/// than merging, which is the behaviour verified against a live domain and
/// recorded in DECISIONS.md D2.
///
/// Faking that faithfully is the point: a fake that merged would let the write
/// orchestration pass its tests and destroy settings in production.
/// </remarks>
public sealed class FakeGroupPolicyGateway : IGroupPolicyGateway, IDisposable
{
    private sealed class FakeGpo
    {
        public required Guid Id { get; init; }
        public required string DisplayName { get; set; }
        public Dictionary<PolicyHive, List<RegistryPolEntry>> Settings { get; } = new();

        /// <summary>
        /// Stands in for a payload belonging to a Client Side Extension Edict does
        /// not understand, such as security settings in GptTmpl.inf. It must survive
        /// a write that only touches Administrative Templates.
        /// </summary>
        public string? ForeignPayload { get; set; }
    }

    private readonly Dictionary<Guid, FakeGpo> _gpos = [];
    private readonly string _scratch = Path.Combine(
        Path.GetTempPath(), $"edict-fake-domain-{Guid.NewGuid():N}");

    public string Domain { get; init; } = "fake.test";

    /// <summary>Every call made, so tests can assert the sequence and not just the outcome.</summary>
    public List<string> Calls { get; } = [];

    /// <summary>Set to make the next import silently drop a setting, simulating a partial write.</summary>
    public Func<List<RegistryPolEntry>, List<RegistryPolEntry>>? CorruptImport { get; set; }

    public Guid AddGpo(
        string displayName,
        IReadOnlyList<RegistryPolEntry>? machine = null,
        IReadOnlyList<RegistryPolEntry>? user = null,
        string? foreignPayload = null)
    {
        var gpo = new FakeGpo { Id = Guid.NewGuid(), DisplayName = displayName, ForeignPayload = foreignPayload };

        if (machine is not null)
        {
            gpo.Settings[PolicyHive.Machine] = [.. machine];
        }

        if (user is not null)
        {
            gpo.Settings[PolicyHive.User] = [.. user];
        }

        _gpos[gpo.Id] = gpo;
        return gpo.Id;
    }

    public IReadOnlyList<RegistryPolEntry> SettingsOf(Guid id, PolicyHive hive) =>
        _gpos[id].Settings.TryGetValue(hive, out var entries) ? entries : [];

    public string? ForeignPayloadOf(Guid id) => _gpos[id].ForeignPayload;

    public bool Exists(Guid id) => _gpos.ContainsKey(id);

    public int Count => _gpos.Count;

    public Task<GpoInventory> GetInventoryAsync(CancellationToken cancellationToken = default)
    {
        Calls.Add("GetInventory");

        var gpos = _gpos.Values.Select(g => new GpoInfo
        {
            Id = g.Id,
            DisplayName = g.DisplayName,
            Domain = Domain,
            CreationTime = DateTimeOffset.UnixEpoch,
            ModificationTime = DateTimeOffset.UnixEpoch,
            Status = GpoStatus.AllSettingsEnabled,
            Computer = new GpoVersion(1, 1),
            User = new GpoVersion(0, 0),
            Links = [],
            Permissions = [],
        }).ToList();

        return Task.FromResult(new GpoInventory(Domain, gpos, DateTimeOffset.UnixEpoch, []));
    }

    public Task<GpoBackupRecord> BackupGpoAsync(
        Guid gpoId,
        string path,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"Backup({gpoId})");

        if (!_gpos.TryGetValue(gpoId, out var gpo))
        {
            throw new GroupPolicyException(GroupPolicyErrorCategory.Unknown, $"No GPO {gpoId:B}.");
        }

        var backupId = Guid.NewGuid();
        var backupPath = Path.Combine(path, backupId.ToString("B").ToUpperInvariant());
        var sysvol = Path.Combine(backupPath, "DomainSysvol", "GPO");

        Directory.CreateDirectory(sysvol);

        // manifest.xml and bkupInfo.xml are hidden in a real backup. Reproducing
        // that here is what makes the copy tests meaningful.
        var manifest = Path.Combine(path, GpoBackupFolder.ManifestFileName);

        if (!File.Exists(manifest))
        {
            File.WriteAllText(manifest, $"<Backups><Backup ID=\"{backupId:B}\"/></Backups>");
            File.SetAttributes(manifest, FileAttributes.Hidden);
        }

        File.WriteAllText(
            Path.Combine(backupPath, GpoBackupFolder.BackupFileName),
            $"<GroupPolicyBackupScheme><GPO>{gpo.DisplayName}</GPO></GroupPolicyBackupScheme>");

        var bkupInfo = Path.Combine(backupPath, "bkupInfo.xml");
        File.WriteAllText(bkupInfo, $"<BackupInst><GPOGuid>{gpoId:B}</GPOGuid></BackupInst>");
        File.SetAttributes(bkupInfo, FileAttributes.Hidden);

        File.WriteAllText(Path.Combine(backupPath, "gpreport.xml"), "<GPO/>");

        if (gpo.ForeignPayload is { } payload)
        {
            // Somewhere only a CSE Edict does not understand would put something.
            var secedit = Path.Combine(sysvol, "Machine", "Microsoft", "Windows NT", "SecEdit");
            Directory.CreateDirectory(secedit);
            File.WriteAllText(Path.Combine(secedit, "GptTmpl.inf"), payload);
        }

        foreach (var (hive, entries) in gpo.Settings)
        {
            if (entries.Count == 0)
            {
                continue;
            }

            var hivePath = Path.Combine(sysvol, hive.ToString());
            Directory.CreateDirectory(hivePath);
            RegistryPolFile.WriteFile(Path.Combine(hivePath, "registry.pol"), entries);
        }

        return Task.FromResult(new GpoBackupRecord(
            backupId, gpoId, gpo.DisplayName, path, DateTimeOffset.UnixEpoch));
    }

    public Task<GpoInfo> CreateGpoAsync(
        string displayName,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"Create({displayName})");

        if (_gpos.Values.Any(g => g.DisplayName == displayName))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"'{displayName}' already exists.");
        }

        var gpo = new FakeGpo { Id = Guid.NewGuid(), DisplayName = displayName };
        _gpos[gpo.Id] = gpo;

        return Task.FromResult(new GpoInfo
        {
            Id = gpo.Id,
            DisplayName = displayName,
            Domain = Domain,
            CreationTime = DateTimeOffset.UnixEpoch,
            ModificationTime = DateTimeOffset.UnixEpoch,
            Status = GpoStatus.AllSettingsEnabled,
            Computer = new GpoVersion(0, 0),
            User = new GpoVersion(0, 0),
            Links = [],
            Permissions = [],
        });
    }

    public Task ImportGpoAsync(
        Guid backupId,
        string path,
        string targetDisplayName,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"Import({backupId} -> {targetDisplayName})");

        var target = _gpos.Values.FirstOrDefault(g => g.DisplayName == targetDisplayName)
            ?? throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"No GPO named '{targetDisplayName}'.");

        var folder = GpoBackupFolder.Open(path, backupId);

        // REPLACE, not merge. Verified behaviour — see DECISIONS.md D2.
        target.Settings.Clear();
        target.ForeignPayload = null;

        foreach (var hive in (PolicyHive[])[PolicyHive.Machine, PolicyHive.User])
        {
            var entries = folder.ReadRegistry(hive).ToList();

            if (CorruptImport is not null && entries.Count > 0)
            {
                entries = CorruptImport(entries);
            }

            if (entries.Count > 0)
            {
                target.Settings[hive] = entries;
            }
        }

        var gptTmpl = Path.Combine(
            folder.SysvolPath, "Machine", "Microsoft", "Windows NT", "SecEdit", "GptTmpl.inf");

        if (File.Exists(gptTmpl))
        {
            target.ForeignPayload = File.ReadAllText(gptTmpl);
        }

        return Task.CompletedTask;
    }

    public Task DeleteGpoAsync(Guid gpoId, CancellationToken cancellationToken = default)
    {
        Calls.Add($"Delete({gpoId})");
        _gpos.Remove(gpoId);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_scratch))
            {
                Directory.Delete(_scratch, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
