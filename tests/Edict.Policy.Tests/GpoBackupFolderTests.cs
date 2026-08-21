using Edict.Policy;

namespace Edict.Policy.Tests;

public sealed class GpoBackupFolderTests : IDisposable
{
    private static readonly Guid BackupId = Guid.Parse("1be5fd2d-5b8d-424e-90ed-d59539e1726c");

    private readonly string _temp = Path.Combine(
        Path.GetTempPath(), $"edict-backup-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_temp))
            {
                foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_temp, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Builds the structure Backup-GPO actually produces, hidden attributes and all.
    /// </summary>
    private string CreateBackup(
        string name = "source",
        Guid? id = null,
        IReadOnlyList<RegistryPolEntry>? machine = null,
        IReadOnlyList<RegistryPolEntry>? user = null,
        bool includeManifest = true)
    {
        var backupId = id ?? BackupId;
        var root = Path.Combine(_temp, name);
        var backup = Path.Combine(root, backupId.ToString("B").ToUpperInvariant());
        var sysvol = Path.Combine(backup, "DomainSysvol", "GPO");

        Directory.CreateDirectory(sysvol);

        if (includeManifest)
        {
            // One manifest per root, shared by every backup in it. Rewriting it
            // would fail anyway: Windows will not overwrite a hidden file.
            var manifest = Path.Combine(root, GpoBackupFolder.ManifestFileName);

            if (!File.Exists(manifest))
            {
                File.WriteAllText(manifest, "<Backups/>");
                File.SetAttributes(manifest, FileAttributes.Hidden);
            }
        }

        var declared = new List<PolicyHive>();
        if (machine is not null) { declared.Add(PolicyHive.Machine); }
        if (user is not null) { declared.Add(PolicyHive.User); }

        File.WriteAllText(
            Path.Combine(backup, GpoBackupFolder.BackupFileName),
            BackupXmlFixture.Create(backupId, declared));

        var bkupInfo = Path.Combine(backup, "bkupInfo.xml");
        File.WriteAllText(bkupInfo, "<BackupInst/>");
        File.SetAttributes(bkupInfo, FileAttributes.Hidden);

        File.WriteAllText(Path.Combine(backup, "gpreport.xml"), "<GPO/>");
        File.WriteAllText(Path.Combine(sysvol, "GPO.cmt"), string.Empty);

        if (machine is not null)
        {
            Directory.CreateDirectory(Path.Combine(sysvol, "Machine"));
            RegistryPolFile.WriteFile(Path.Combine(sysvol, "Machine", "registry.pol"), machine);
        }

        if (user is not null)
        {
            Directory.CreateDirectory(Path.Combine(sysvol, "User"));
            RegistryPolFile.WriteFile(Path.Combine(sysvol, "User", "registry.pol"), user);
        }

        return root;
    }

    private static RegistryPolEntry Setting(string name, uint value = 1) =>
        RegistryPolEntry.Dword(@"Software\Policies\Edict", name, value);

    // --- Opening --------------------------------------------------------------

    [Fact]
    public void Opens_a_backup_and_finds_its_identifier()
    {
        var folder = GpoBackupFolder.Open(CreateBackup());

        Assert.Equal(BackupId, folder.BackupId);
        Assert.True(File.Exists(folder.ManifestPath));
    }

    [Fact]
    public void Locates_registry_pol_for_each_hive()
    {
        var root = CreateBackup(machine: [Setting("M")], user: [Setting("U")]);
        var folder = GpoBackupFolder.Open(root);

        Assert.True(folder.HasRegistryPol(PolicyHive.Machine));
        Assert.True(folder.HasRegistryPol(PolicyHive.User));

        Assert.EndsWith(
            Path.Combine("DomainSysvol", "GPO", "Machine", "registry.pol"),
            folder.RegistryPolPath(PolicyHive.Machine));
    }

    [Fact]
    public void A_hive_with_no_settings_has_no_file_and_reads_as_empty()
    {
        var folder = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));

        Assert.False(folder.HasRegistryPol(PolicyHive.User));
        Assert.Empty(folder.ReadRegistry(PolicyHive.User));
    }

    [Fact]
    public void A_missing_folder_is_rejected()
    {
        var ex = Assert.Throws<GpoBackupException>(
            () => GpoBackupFolder.Open(Path.Combine(_temp, "nope")));

        Assert.Contains("no backup folder", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_folder_with_no_backup_inside_is_rejected()
    {
        var root = Path.Combine(_temp, "bare");
        Directory.CreateDirectory(root);

        var ex = Assert.Throws<GpoBackupException>(() => GpoBackupFolder.Open(root));

        Assert.Contains("backup-id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Two_backups_in_one_folder_must_be_disambiguated()
    {
        var second = Guid.Parse("2be5fd2d-5b8d-424e-90ed-d59539e1726c");

        var root = CreateBackup(name: "multi");
        CreateBackup(name: "multi", id: second);

        var ex = Assert.Throws<GpoBackupException>(() => GpoBackupFolder.Open(root));
        Assert.Contains("2 backups", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Naming one resolves it.
        Assert.Equal(second, GpoBackupFolder.Open(root, second).BackupId);
    }

    [Fact]
    public void An_unknown_backup_id_is_rejected()
    {
        var root = CreateBackup();

        var ex = Assert.Throws<GpoBackupException>(() => GpoBackupFolder.Open(root, Guid.NewGuid()));

        Assert.Contains("no backup with id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // --- The hidden-file trap -------------------------------------------------

    [Fact]
    public void Dotnet_enumeration_includes_hidden_files()
    {
        // The copy relies on this. PowerShell's Get-ChildItem needs -Force and does
        // not, which is how manifest.xml was first concluded not to exist at all.
        // If this ever changes, CopyTo silently starts producing broken backups.
        var root = CreateBackup();

        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(Path.GetFileName)
            .ToList();

        Assert.Contains(GpoBackupFolder.ManifestFileName, files);
        Assert.Contains("bkupInfo.xml", files);
    }

    [Fact]
    public void Copying_carries_the_hidden_files()
    {
        // DECISIONS.md D21: a copy that skips hidden files produces a backup with no
        // manifest, which Import-GPO rejects.
        var source = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));
        var destination = Path.Combine(_temp, "copy");

        var copy = source.CopyTo(destination);

        Assert.True(File.Exists(copy.ManifestPath), "manifest.xml did not survive the copy.");
        Assert.True(File.Exists(Path.Combine(copy.BackupPath, "bkupInfo.xml")));
        Assert.True(File.GetAttributes(copy.ManifestPath).HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public void Copying_carries_the_whole_tree()
    {
        var source = GpoBackupFolder.Open(
            CreateBackup(machine: [Setting("M")], user: [Setting("U")]));

        var copy = source.CopyTo(Path.Combine(_temp, "copy"));

        var original = Relative(source.RootPath);
        var copied = Relative(copy.RootPath);

        Assert.Equal(original, copied);

        static string[] Relative(string root) =>
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(f => f[(root.Length + 1)..])
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    [Fact]
    public void A_backup_missing_its_manifest_is_rejected_by_name()
    {
        var root = CreateBackup(includeManifest: false);

        var ex = Assert.Throws<GpoBackupException>(() => GpoBackupFolder.Open(root));

        // The message names the likely cause, because "invalid backup" would send
        // an operator looking in the wrong place entirely.
        Assert.Contains("hidden", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Import-GPO", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Copying_into_a_non_empty_folder_is_refused()
    {
        var source = GpoBackupFolder.Open(CreateBackup());
        var destination = Path.Combine(_temp, "occupied");

        Directory.CreateDirectory(destination);
        File.WriteAllText(Path.Combine(destination, "something.txt"), "in the way");

        var ex = Assert.Throws<GpoBackupException>(() => source.CopyTo(destination));

        Assert.Contains("not empty", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Copying_into_an_empty_folder_is_allowed()
    {
        var source = GpoBackupFolder.Open(CreateBackup());
        var destination = Path.Combine(_temp, "empty");

        Directory.CreateDirectory(destination);

        Assert.Equal(BackupId, source.CopyTo(destination).BackupId);
    }

    // --- Reading and writing settings -----------------------------------------

    [Fact]
    public void Reads_the_settings_in_a_backup()
    {
        var folder = GpoBackupFolder.Open(
            CreateBackup(machine: [Setting("First", 1), Setting("Second", 2)]));

        var entries = folder.ReadRegistry(PolicyHive.Machine);

        Assert.Equal(2, entries.Count);
        Assert.Equal(2u, entries[1].AsDword());
    }

    [Fact]
    public void Replaces_the_settings_in_a_copy_without_touching_the_original()
    {
        var source = GpoBackupFolder.Open(CreateBackup(machine: [Setting("Original")]));
        var copy = source.CopyTo(Path.Combine(_temp, "copy"));

        copy.WriteRegistry(PolicyHive.Machine, [Setting("Replacement", 9)]);

        Assert.Equal("Replacement", copy.ReadRegistry(PolicyHive.Machine).Single().ValueName);
        Assert.Equal("Original", source.ReadRegistry(PolicyHive.Machine).Single().ValueName);
    }

    [Fact]
    public void Writing_settings_to_a_hive_that_had_none_creates_the_file()
    {
        var folder = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));

        Assert.False(folder.HasRegistryPol(PolicyHive.User));

        folder.WriteRegistry(PolicyHive.User, [Setting("U")]);

        Assert.True(folder.HasRegistryPol(PolicyHive.User));
        Assert.Equal("U", folder.ReadRegistry(PolicyHive.User).Single().ValueName);
    }

    [Fact]
    public void Writing_no_settings_removes_the_file_rather_than_leaving_an_empty_one()
    {
        // Backup-GPO omits the file for a hive with no settings. Leaving an empty
        // one behind would make the backup differ from anything Windows produces.
        var folder = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));

        folder.WriteRegistry(PolicyHive.Machine, []);

        Assert.False(folder.HasRegistryPol(PolicyHive.Machine));
        Assert.Empty(folder.ReadRegistry(PolicyHive.Machine));
    }

    [Fact]
    public void Adding_settings_to_a_hive_that_had_none_declares_them_in_the_manifest()
    {
        // The bug a live-domain run found: Import-GPO copies what Backup.xml
        // declares, not what is in the folder, so writing the file alone produced
        // an import that reported success and configured nothing. See D22.
        var folder = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));

        Assert.False(folder.DeclaresRegistryPol(PolicyHive.User));

        folder.WriteRegistry(PolicyHive.User, [Setting("U")]);

        Assert.True(folder.DeclaresRegistryPol(PolicyHive.User));
        Assert.True(folder.HasRegistryPol(PolicyHive.User));
    }

    [Fact]
    public void Emptying_a_hive_withdraws_its_declaration_too()
    {
        var folder = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));

        Assert.True(folder.DeclaresRegistryPol(PolicyHive.Machine));

        folder.WriteRegistry(PolicyHive.Machine, []);

        Assert.False(folder.DeclaresRegistryPol(PolicyHive.Machine));
        Assert.False(folder.HasRegistryPol(PolicyHive.Machine));
    }

    [Fact]
    public void A_copy_stays_valid_after_its_settings_are_replaced()
    {
        var source = GpoBackupFolder.Open(CreateBackup(machine: [Setting("M")]));
        var copy = source.CopyTo(Path.Combine(_temp, "copy"));

        copy.WriteRegistry(PolicyHive.Machine, [Setting("A"), Setting("B", 2)]);

        // Would throw if the manifest or Backup.xml had been disturbed.
        copy.Validate();
    }
}
