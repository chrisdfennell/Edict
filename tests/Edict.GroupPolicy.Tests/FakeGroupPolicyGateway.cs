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

        // A realistic Backup.xml, declaring exactly the hives that were backed up.
        // Import-GPO copies what this declares rather than what is in the folder
        // (DECISIONS.md D22), and ImportGpoAsync below honours that — so a change
        // that writes registry.pol without declaring it fails here, as it did
        // against a real domain.
        File.WriteAllText(
            Path.Combine(backupPath, GpoBackupFolder.BackupFileName),
            BuildBackupXml(gpoId, gpo.Settings.Where(s => s.Value.Count > 0).Select(s => s.Key)));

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
            // The behaviour that cost a live-domain run to discover: a registry.pol
            // the manifest does not declare is simply not copied, and the import
            // reports success having done nothing.
            if (!folder.DeclaresRegistryPol(hive))
            {
                continue;
            }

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

    /// <summary>
    /// Containers a GPO can be linked to, keyed by distinguished name, each with the
    /// GPOs currently linked to it. Links live on the container in the real directory
    /// too, which is why they are held here rather than on <see cref="FakeGpo"/>.
    /// </summary>
    private readonly Dictionary<string, (ScopeOfManagement Scope, List<Guid> Links)> _scopes =
        new(StringComparer.OrdinalIgnoreCase);

    public void AddScope(
        string distinguishedName,
        string name,
        SomType type = SomType.OrganizationalUnit,
        bool blocksInheritance = false)
    {
        _scopes[distinguishedName] = (
            new ScopeOfManagement(distinguishedName, name, name, type, blocksInheritance, []),
            []);
    }

    /// <summary>The GPOs linked to a container, in link order.</summary>
    public IReadOnlyList<Guid> LinksOn(string distinguishedName) =>
        _scopes.TryGetValue(distinguishedName, out var scope) ? scope.Links : [];

    public Task<IReadOnlyList<ScopeOfManagement>> GetScopesOfManagementAsync(
        CancellationToken cancellationToken = default)
    {
        Calls.Add("GetScopes");

        return Task.FromResult<IReadOnlyList<ScopeOfManagement>>(
            [.. _scopes.Values.Select(s => s.Scope with { LinkedGpoIds = [.. s.Links] })]);
    }

    public Task LinkGpoAsync(
        Guid gpoId,
        string targetDistinguishedName,
        bool linkEnabled = true,
        bool enforced = false,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"Link({gpoId} -> {targetDistinguishedName})");

        if (!_gpos.ContainsKey(gpoId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"There is no GPO with ID {gpoId}.");
        }

        if (!_scopes.TryGetValue(targetDistinguishedName, out var scope))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"There is no container '{targetDistinguishedName}'.");
        }

        // New-GPLink fails rather than making a second link to the same place.
        if (scope.Links.Contains(gpoId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, "That GPO is already linked to that container.");
        }

        scope.Links.Add(gpoId);
        return Task.CompletedTask;
    }

    public Task UpdateGpoLinkAsync(
        Guid gpoId,
        string targetDistinguishedName,
        bool linkEnabled,
        bool enforced,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"UpdateLink({gpoId} -> {targetDistinguishedName}, "
            + $"enabled={linkEnabled}, enforced={enforced})");

        if (!_scopes.TryGetValue(targetDistinguishedName, out var scope) || !scope.Links.Contains(gpoId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, "That GPO is not linked to that container.");
        }

        return Task.CompletedTask;
    }

    public Task UnlinkGpoAsync(
        Guid gpoId,
        string targetDistinguishedName,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"Unlink({gpoId} -> {targetDistinguishedName})");

        if (!_scopes.TryGetValue(targetDistinguishedName, out var scope) || !scope.Links.Remove(gpoId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, "That GPO is not linked to that container.");
        }

        return Task.CompletedTask;
    }

    /// <summary>WMI filters the fake domain defines, and which GPO uses which.</summary>
    private readonly List<WmiFilterDefinition> _wmiFilters = [];
    private readonly Dictionary<Guid, Guid> _assignedFilters = [];

    public WmiFilterDefinition AddWmiFilter(string name, string query = "SELECT * FROM Win32_OperatingSystem")
    {
        var filter = new WmiFilterDefinition(
            Guid.NewGuid(),
            name,
            $"{name} description",
            [new WmiFilterQuery("root\\CIMv2", query)],
            $"1;3;10;{query.Length};WQL;root\\CIMv2;{query};",
            "fake",
            $"CN={{{Guid.NewGuid()}}},CN=SOM,CN=WMIPolicy,CN=System,DC=contoso,DC=com",
            null);

        _wmiFilters.Add(filter);
        return filter;
    }

    /// <summary>The filter currently assigned to a GPO, if any.</summary>
    public Guid? FilterOn(Guid gpoId) =>
        _assignedFilters.TryGetValue(gpoId, out var id) ? id : null;

    public Task<IReadOnlyList<WmiFilterDefinition>> GetWmiFiltersAsync(
        CancellationToken cancellationToken = default)
    {
        Calls.Add("GetWmiFilters");
        return Task.FromResult<IReadOnlyList<WmiFilterDefinition>>([.. _wmiFilters]);
    }

    public Task<string?> SetWmiFilterAsync(
        Guid gpoId,
        Guid? filterId,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"SetWmiFilter({gpoId}, {filterId?.ToString() ?? "none"})");

        if (!_gpos.ContainsKey(gpoId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"There is no GPO with ID {gpoId}.");
        }

        if (filterId is null)
        {
            _assignedFilters.Remove(gpoId);
            return Task.FromResult<string?>(null);
        }

        // Assigning a filter the domain does not define fails rather than leaving a
        // dangling reference, which is what a GPO with a broken filter would be.
        var filter = _wmiFilters.FirstOrDefault(f => f.Id == filterId)
            ?? throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"There is no WMI filter with ID {filterId}.");

        _assignedFilters[gpoId] = filter.Id;
        return Task.FromResult<string?>(filter.Name);
    }

    /// <summary>
    /// Permissions per GPO, keyed by trustee name. Modelled as one level per
    /// trustee rather than a set of rights, because that is what Set-GPPermission
    /// exposes and what Get-GPPermission reports back.
    /// </summary>
    private readonly Dictionary<Guid, Dictionary<string, GpoPermissionLevel>> _permissions = [];

    /// <summary>Principals the fake directory can find.</summary>
    private readonly List<DirectoryPrincipal> _principals =
    [
        new("Authenticated Users", "Authenticated Users", null, "S-1-5-11", TrusteeType.Group, true),
        new("Everyone", "Everyone", null, "S-1-1-0", TrusteeType.Group, true),
    ];

    public void AddPrincipal(string name, TrusteeType type = TrusteeType.Group, string? sid = null) =>
        _principals.Add(new DirectoryPrincipal(
            name, name, $"CN={name},DC=contoso,DC=com", sid, type, false));

    /// <summary>The permission level a trustee currently holds on a GPO.</summary>
    public GpoPermissionLevel PermissionOn(Guid gpoId, string trustee) =>
        _permissions.TryGetValue(gpoId, out var held) && held.TryGetValue(trustee, out var level)
            ? level
            : GpoPermissionLevel.None;

    public Task<PrincipalSearchResult> FindPrincipalsAsync(
        string term,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"FindPrincipals({term})");

        if (string.IsNullOrWhiteSpace(term))
        {
            return Task.FromResult(new PrincipalSearchResult([], false));
        }

        return Task.FromResult(new PrincipalSearchResult(
            [.. _principals
                .Where(p => p.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.IsWellKnown)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)],
            false));
    }

    public Task<GpoPermissionResult> SetGpoPermissionAsync(
        Guid gpoId,
        string trusteeName,
        TrusteeType trusteeType,
        GpoPermissionLevel level,
        CancellationToken cancellationToken = default)
    {
        Calls.Add($"SetPermission({gpoId}, {trusteeName}, {level})");

        if (!_gpos.ContainsKey(gpoId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown, $"There is no GPO with ID {gpoId}.");
        }

        // Set-GPPermission fails on a trustee the directory does not hold, rather
        // than creating a dangling ACE, so the fake does too.
        if (!_principals.Any(p => p.Name.Equals(trusteeName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.Unknown,
                $"'{trusteeName}' was not found in the directory.");
        }

        if (!_permissions.TryGetValue(gpoId, out var held))
        {
            held = new Dictionary<string, GpoPermissionLevel>(StringComparer.OrdinalIgnoreCase);
            _permissions[gpoId] = held;
        }

        // The script passes -Replace, so the level is set outright rather than only
        // ever being raised. A fake that quietly refused to lower a permission would
        // hide the exact bug that flag exists to prevent.
        if (level == GpoPermissionLevel.None)
        {
            held.Remove(trusteeName);
        }
        else
        {
            held[trusteeName] = level;
        }

        return Task.FromResult(new GpoPermissionResult(
            [.. held.Select(kv => new GpoTrustee(
                kv.Key,
                _principals.FirstOrDefault(p =>
                    p.Name.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))?.Sid,
                kv.Value == GpoPermissionLevel.Apply ? GpoPermission.Apply : GpoPermission.Read,
                Denied: false))],
            ReadBackError: null));
    }

    private const string BkpNamespace = "http://www.microsoft.com/GroupPolicy/GPOOperations";
    private const string RegistryExtensionId = "{35378EAC-683F-11D2-A89A-00C04FBBCFA2}";

    /// <summary>
    /// A Backup.xml in the shape Backup-GPO produces, declaring exactly the hives
    /// whose registry.pol was written. Captured from a real domain.
    /// </summary>
    private static string BuildBackupXml(Guid gpoId, IEnumerable<PolicyHive> declaredHives)
    {
        var id = gpoId.ToString("B").ToUpperInvariant();
        var sysvol = $@"\\dc.fake.test\sysvol\FAKE.TEST\Policies\{id}";

        var files = string.Concat(declaredHives.Select(hive =>
        {
            var token = hive == PolicyHive.Machine ? "%GPO_MACH_FSPATH%" : "%GPO_USER_FSPATH%";

            return $"""<FSObjectFile bkp:Path="{token}\registry.pol" bkp:SourceExpandedPath="{sysvol}\{hive}\registry.pol" bkp:Location="DomainSysvol\GPO\{hive}\registry.pol"/>""";
        }));

        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <GroupPolicyBackupScheme bkp:version="2.0" xmlns:bkp="{BkpNamespace}"><GroupPolicyObject>
            <GroupPolicyExtension bkp:ID="{RegistryExtensionId}" bkp:DescName="Registry">{files}<FSObjectFile bkp:Path="%GPO_FSPATH%\Adm\*.*" bkp:SourceExpandedPath="{sysvol}\Adm\*.*"/>
            </GroupPolicyExtension></GroupPolicyObject></GroupPolicyBackupScheme>
            """;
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
