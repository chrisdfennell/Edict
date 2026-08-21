using System.Xml.Linq;
using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Import-GPO copies what Backup.xml declares, not what is in the folder. These
/// pin the declaration behaviour that discovery cost a live-domain run to find —
/// see DECISIONS.md D22.
/// </summary>
public sealed class BackupManifestTests : IDisposable
{
    private static readonly Guid GpoId = Guid.Parse("30c07996-cd0b-4e0b-a746-6c6235d095b3");

    private readonly string _temp = Path.Combine(
        Path.GetTempPath(), $"edict-manifest-test-{Guid.NewGuid():N}");

    public BackupManifestTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string WriteManifest(string contents)
    {
        var path = Path.Combine(_temp, $"Backup-{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, contents);
        return path;
    }

    private string EmptyGpoManifest() => WriteManifest(BackupXmlFixture.Create(GpoId));

    private static XElement? RegistryPolEntry(string path, PolicyHive hive)
    {
        var document = XDocument.Load(path);
        XNamespace bkp = document.Root!.GetNamespaceOfPrefix("bkp")!.NamespaceName;

        return document.Descendants()
            .Where(e => e.Name.LocalName == "FSObjectFile")
            .FirstOrDefault(e =>
                (string?)e.Attribute(bkp + "Location") == BackupManifest.LocationFor(hive));
    }

    private static string? Attribute(XElement element, string name)
    {
        XNamespace bkp = element.Document!.Root!.GetNamespaceOfPrefix("bkp")!.NamespaceName;
        return (string?)element.Attribute(bkp + name);
    }

    // --- Detection ------------------------------------------------------------

    [Fact]
    public void A_backup_of_a_gpo_with_no_admin_templates_declares_no_registry_pol()
    {
        // This is the case that silently did nothing: the Registry extension element
        // is present, but with no file location under it.
        var path = EmptyGpoManifest();

        Assert.False(BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));
        Assert.False(BackupManifest.DeclaresRegistryPol(path, PolicyHive.User));
    }

    [Fact]
    public void A_backup_that_already_declares_it_is_recognised()
    {
        var path = WriteManifest(BackupXmlFixture.Create(GpoId, [PolicyHive.Machine]));

        Assert.True(BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));
        Assert.False(BackupManifest.DeclaresRegistryPol(path, PolicyHive.User));
    }

    // --- Declaring ------------------------------------------------------------

    [Fact]
    public void Declaring_adds_an_entry_in_microsofts_own_form()
    {
        var path = EmptyGpoManifest();

        Assert.True(BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine));

        var entry = RegistryPolEntry(path, PolicyHive.Machine);
        Assert.NotNull(entry);

        // Captured verbatim from a real Backup-GPO output.
        Assert.Equal(@"%GPO_MACH_FSPATH%\registry.pol", Attribute(entry, "Path"));
        Assert.Equal(@"DomainSysvol\GPO\Machine\registry.pol", Attribute(entry, "Location"));
        Assert.EndsWith(
            @"\Machine\registry.pol",
            Attribute(entry, "SourceExpandedPath"),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_user_hive_uses_its_own_path_token()
    {
        var path = EmptyGpoManifest();

        BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.User);

        var entry = RegistryPolEntry(path, PolicyHive.User);
        Assert.NotNull(entry);
        Assert.Equal(@"%GPO_USER_FSPATH%\registry.pol", Attribute(entry, "Path"));
        Assert.Equal(@"DomainSysvol\GPO\User\registry.pol", Attribute(entry, "Location"));
    }

    [Fact]
    public void The_source_path_is_derived_from_the_gpos_own_sysvol_root()
    {
        // Reusing a path already in the document beats reconstructing a UNC from a
        // domain name and a GUID, which is one more thing to get wrong.
        var path = EmptyGpoManifest();

        BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine);

        var source = Attribute(RegistryPolEntry(path, PolicyHive.Machine)!, "SourceExpandedPath");

        Assert.Equal(
            $@"\\dc.example.test\sysvol\EXAMPLE.TEST\Policies\{GpoId.ToString("B").ToUpperInvariant()}\Machine\registry.pol",
            source);
    }

    [Fact]
    public void Registry_pol_is_declared_before_the_legacy_adm_folder()
    {
        // Matching the order Microsoft writes, so our output is indistinguishable.
        var path = EmptyGpoManifest();

        BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine);

        var document = XDocument.Load(path);

        var files = document.Descendants()
            .First(e => e.Name.LocalName == "GroupPolicyExtension")
            .Elements()
            .Where(e => e.Name.LocalName == "FSObjectFile")
            .Select(e => Attribute(e, "Path"))
            .ToList();

        Assert.Equal(@"%GPO_MACH_FSPATH%\registry.pol", files[0]);
        Assert.Equal(@"%GPO_FSPATH%\Adm\*.*", files[1]);
    }

    [Fact]
    public void Declaring_twice_does_not_duplicate_the_entry()
    {
        var path = EmptyGpoManifest();

        Assert.True(BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine));
        Assert.False(BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine));

        var document = XDocument.Load(path);

        var count = document.Descendants()
            .Count(e => e.Name.LocalName == "FSObjectFile"
                && Attribute(e, "Location") == BackupManifest.LocationFor(PolicyHive.Machine));

        Assert.Equal(1, count);
    }

    [Fact]
    public void Both_hives_can_be_declared_independently()
    {
        var path = EmptyGpoManifest();

        BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine);
        BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.User);

        Assert.True(BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));
        Assert.True(BackupManifest.DeclaresRegistryPol(path, PolicyHive.User));
    }

    [Fact]
    public void Nothing_else_in_the_document_is_disturbed()
    {
        var path = EmptyGpoManifest();
        var before = XDocument.Load(path);

        BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine);

        var after = XDocument.Load(path);

        // Every other extension, and the core settings, survive untouched.
        Assert.Equal(
            before.Descendants().Count(e => e.Name.LocalName == "GroupPolicyExtension"),
            after.Descendants().Count(e => e.Name.LocalName == "GroupPolicyExtension"));

        Assert.Equal(
            before.Descendants().First(e => e.Name.LocalName == "GroupPolicyCoreSettings").ToString(),
            after.Descendants().First(e => e.Name.LocalName == "GroupPolicyCoreSettings").ToString());

        Assert.NotNull(after.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "FSObjectFile"
                && Attribute(e, "Location") == @"DomainSysvol\GPO\GPO.cmt"));
    }

    [Fact]
    public void The_bkp_namespace_is_read_from_the_document_not_assumed()
    {
        // A different Windows version could use a different URI. Hard-coding one
        // would make this silently stop working.
        var path = WriteManifest(
            BackupXmlFixture.Create(GpoId, bkpNamespace: "urn:something-else-entirely"));

        Assert.True(BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine));
        Assert.True(BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));
    }

    [Fact]
    public void A_manifest_with_no_registry_extension_gets_one()
    {
        // Not seen in the wild — every backup examined carries the element even when
        // the GPO has no settings. Handled so an unexpected shape still works.
        var path = WriteManifest(BackupXmlFixture.WithoutRegistryExtension(GpoId));

        Assert.True(BackupManifest.EnsureRegistryPolDeclared(path, PolicyHive.Machine));
        Assert.True(BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));
    }

    // --- Removing -------------------------------------------------------------

    [Fact]
    public void Removing_takes_the_declaration_away_again()
    {
        var path = WriteManifest(BackupXmlFixture.Create(GpoId, [PolicyHive.Machine]));

        Assert.True(BackupManifest.RemoveRegistryPolDeclaration(path, PolicyHive.Machine));
        Assert.False(BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));

        // The legacy Adm entry, and everything else, stays.
        var document = XDocument.Load(path);
        Assert.Contains(
            document.Descendants().Where(e => e.Name.LocalName == "FSObjectFile"),
            e => Attribute(e, "Path") == @"%GPO_FSPATH%\Adm\*.*");
    }

    [Fact]
    public void Removing_what_is_not_there_is_harmless()
    {
        var path = EmptyGpoManifest();

        Assert.False(BackupManifest.RemoveRegistryPolDeclaration(path, PolicyHive.Machine));
    }

    [Fact]
    public void Unreadable_xml_is_reported_clearly()
    {
        var path = WriteManifest("this is not xml at all");

        var ex = Assert.Throws<GpoBackupException>(
            () => BackupManifest.DeclaresRegistryPol(path, PolicyHive.Machine));

        Assert.Contains("not readable as XML", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
