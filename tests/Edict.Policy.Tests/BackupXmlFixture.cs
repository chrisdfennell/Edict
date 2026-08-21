namespace Edict.Policy.Tests;

/// <summary>
/// Builds a Backup.xml shaped like the ones Backup-GPO produces, captured from a
/// real domain.
/// </summary>
/// <remarks>
/// The namespace URI here is representative. Nothing under test depends on it:
/// <see cref="Edict.Policy.BackupManifest"/> reads the prefix's namespace from the
/// document, so a different URI on a different Windows version still works. One of
/// the tests proves that by using a deliberately different one.
/// </remarks>
internal static class BackupXmlFixture
{
    public const string DefaultNamespace = "http://www.microsoft.com/GroupPolicy/GPOOperations";

    public const string RegistryExtensionId = "{35378EAC-683F-11D2-A89A-00C04FBBCFA2}";
    private const string CommentExtensionId = "{F15C46CD-82A0-4C2D-A210-5D0D3182A418}";

    /// <summary>
    /// <paramref name="declaredHives"/> lists the hives whose registry.pol the
    /// backup declares. An empty list reproduces a backup of a GPO with no
    /// Administrative Template settings — which still carries the Registry
    /// extension element, just with no file location under it.
    /// </summary>
    public static string Create(
        Guid gpoId,
        IReadOnlyList<PolicyHive>? declaredHives = null,
        string bkpNamespace = DefaultNamespace)
    {
        var sysvol = $@"\\dc.example.test\sysvol\EXAMPLE.TEST\Policies\{gpoId.ToString("B").ToUpperInvariant()}";

        var registryFiles = string.Concat((declaredHives ?? []).Select(hive =>
        {
            var token = hive == PolicyHive.Machine ? "%GPO_MACH_FSPATH%" : "%GPO_USER_FSPATH%";

            return $"""<FSObjectFile bkp:Path="{token}\registry.pol" bkp:SourceExpandedPath="{sysvol}\{hive}\registry.pol" bkp:Location="DomainSysvol\GPO\{hive}\registry.pol"/>""";
        }));

        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <GroupPolicyBackupScheme bkp:version="2.0" bkp:type="GroupPolicyBackupTemplate" xmlns:bkp="{bkpNamespace}">
            <GroupPolicyObject><SecurityGroups/><FilePaths/>
            <GroupPolicyCoreSettings><ID>{gpoId.ToString("B").ToUpperInvariant()}</ID><Domain>EXAMPLE.TEST</Domain></GroupPolicyCoreSettings>
            <GroupPolicyExtension bkp:ID="{RegistryExtensionId}" bkp:DescName="Registry">{registryFiles}<FSObjectFile bkp:Path="%GPO_FSPATH%\Adm\*.*" bkp:SourceExpandedPath="{sysvol}\Adm\*.*"/>
            </GroupPolicyExtension>
            <GroupPolicyExtension bkp:ID="{CommentExtensionId}" bkp:DescName="Unknown Extension"><FSObjectFile bkp:Path="%GPO_FSPATH%\GPO.cmt" bkp:SourceExpandedPath="{sysvol}\GPO.cmt" bkp:Location="DomainSysvol\GPO\GPO.cmt"/></GroupPolicyExtension></GroupPolicyObject>
            </GroupPolicyBackupScheme>
            """;
    }

    /// <summary>A backup whose Registry extension element is absent altogether.</summary>
    public static string WithoutRegistryExtension(Guid gpoId)
    {
        var sysvol = $@"\\dc.example.test\sysvol\EXAMPLE.TEST\Policies\{gpoId.ToString("B").ToUpperInvariant()}";

        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <GroupPolicyBackupScheme bkp:version="2.0" xmlns:bkp="{DefaultNamespace}">
            <GroupPolicyObject><SecurityGroups/>
            <GroupPolicyExtension bkp:ID="{CommentExtensionId}" bkp:DescName="Unknown Extension"><FSObjectFile bkp:Path="%GPO_FSPATH%\GPO.cmt" bkp:SourceExpandedPath="{sysvol}\GPO.cmt" bkp:Location="DomainSysvol\GPO\GPO.cmt"/></GroupPolicyExtension></GroupPolicyObject>
            </GroupPolicyBackupScheme>
            """;
    }
}
