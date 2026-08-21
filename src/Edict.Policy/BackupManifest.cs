using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Edict.Policy;

/// <summary>
/// Reads and minimally amends a backup's <c>Backup.xml</c>.
/// </summary>
/// <remarks>
/// <para>
/// <c>Import-GPO</c> copies the files <c>Backup.xml</c> declares, not the files
/// present in the folder. A <c>registry.pol</c> written into the tree without a
/// matching declaration is ignored, and the import reports success having
/// configured nothing — see DECISIONS.md D22, found by running the write path
/// against a live domain.
/// </para>
/// <para>
/// The declaration Microsoft produces for a GPO that has Administrative Template
/// settings looks like this, and is reproduced exactly:
/// </para>
/// <code>
/// &lt;GroupPolicyExtension bkp:ID="{35378EAC-683F-11D2-A89A-00C04FBBCFA2}" bkp:DescName="Registry"&gt;
///   &lt;FSObjectFile bkp:Path="%GPO_MACH_FSPATH%\registry.pol"
///                 bkp:SourceExpandedPath="\\dc\sysvol\domain\Policies\{id}\Machine\registry.pol"
///                 bkp:Location="DomainSysvol\GPO\Machine\registry.pol"/&gt;
///   &lt;FSObjectFile bkp:Path="%GPO_FSPATH%\Adm\*.*" bkp:SourceExpandedPath="..."/&gt;
/// &lt;/GroupPolicyExtension&gt;
/// </code>
/// <para>
/// This adds or removes that one element and nothing else. Whitespace is preserved
/// and formatting is disabled on save, so the rest of the document is left as
/// Microsoft wrote it. That keeps D20 intact in spirit: we still do not author
/// backup metadata, we declare one file whose format we have proven.
/// </para>
/// </remarks>
public static partial class BackupManifest
{
    /// <summary>The Client Side Extension GUID for Administrative Templates.</summary>
    public const string RegistryExtensionId = "{35378EAC-683F-11D2-A89A-00C04FBBCFA2}";

    private const string RegistryExtensionName = "Registry";

    [GeneratedRegex(@"^(?<root>.*\\Policies\\\{[^}]+\}\\)", RegexOptions.IgnoreCase)]
    private static partial Regex GpoSysvolRoot();

    /// <summary>Where the file sits inside the backup folder.</summary>
    public static string LocationFor(PolicyHive hive) =>
        $@"DomainSysvol\GPO\{hive}\{GpoBackupFolder.RegistryPolFileName}";

    /// <summary>The token Microsoft uses for the hive's folder in SYSVOL.</summary>
    private static string PathTokenFor(PolicyHive hive) =>
        hive == PolicyHive.Machine
            ? $@"%GPO_MACH_FSPATH%\{GpoBackupFolder.RegistryPolFileName}"
            : $@"%GPO_USER_FSPATH%\{GpoBackupFolder.RegistryPolFileName}";

    public static bool DeclaresRegistryPol(string backupXmlPath, PolicyHive hive)
    {
        var document = Load(backupXmlPath);
        var bkp = BkpNamespace(document);

        return FindRegistryPolEntry(document, bkp, hive) is not null;
    }

    /// <summary>
    /// Ensures the manifest declares this hive's <c>registry.pol</c>. Returns true
    /// if a declaration was added.
    /// </summary>
    public static bool EnsureRegistryPolDeclared(string backupXmlPath, PolicyHive hive)
    {
        var document = Load(backupXmlPath);
        var bkp = BkpNamespace(document);

        if (FindRegistryPolEntry(document, bkp, hive) is not null)
        {
            return false;
        }

        var extension = FindRegistryExtension(document, bkp)
            ?? CreateRegistryExtension(document, bkp);

        var entry = new XElement(
            extension.Name.Namespace + "FSObjectFile",
            new XAttribute(bkp + "Path", PathTokenFor(hive)),
            new XAttribute(bkp + "SourceExpandedPath", SourceExpandedPathFor(document, bkp, hive)),
            new XAttribute(bkp + "Location", LocationFor(hive)));

        // Microsoft writes registry.pol ahead of the legacy Adm\*.* entry; match it.
        extension.AddFirst(entry);

        Save(document, backupXmlPath);

        return true;
    }

    /// <summary>
    /// Removes this hive's declaration, for when a write leaves a hive with no
    /// Administrative Template settings. Returns true if one was removed.
    /// </summary>
    public static bool RemoveRegistryPolDeclaration(string backupXmlPath, PolicyHive hive)
    {
        var document = Load(backupXmlPath);
        var bkp = BkpNamespace(document);

        var entry = FindRegistryPolEntry(document, bkp, hive);

        if (entry is null)
        {
            return false;
        }

        entry.Remove();
        Save(document, backupXmlPath);

        return true;
    }

    private static XDocument Load(string path)
    {
        try
        {
            // PreserveWhitespace so the document comes back out as it went in apart
            // from the one element we touch.
            return XDocument.Load(path, LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new GpoBackupException($"'{path}' is not readable as XML: {ex.Message}");
        }
    }

    private static void Save(XDocument document, string path)
    {
        // Backup.xml is not marked hidden, but a read-only attribute would stop the
        // write with an access error that reads like a permissions problem.
        if (File.Exists(path))
        {
            var attributes = File.GetAttributes(path);

            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }

        document.Save(path, SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// The namespace the bkp: prefix maps to, read from the document rather than
    /// assumed, so a change of URI between Windows versions cannot break this.
    /// </summary>
    private static XNamespace BkpNamespace(XDocument document)
    {
        var root = document.Root
            ?? throw new GpoBackupException("Backup.xml has no root element.");

        var declared = root.GetNamespaceOfPrefix("bkp");

        if (declared is not null)
        {
            return declared;
        }

        // Fall back to whatever namespace the existing attributes actually use.
        var attribute = root.Descendants()
            .SelectMany(e => e.Attributes())
            .FirstOrDefault(a => a.Name.LocalName == "Location" || a.Name.LocalName == "ID");

        return attribute?.Name.Namespace
            ?? throw new GpoBackupException(
                "Backup.xml declares no 'bkp' namespace and carries no attribute using one, " +
                "so its structure is not one this understands.");
    }

    private static XElement? FindRegistryExtension(XDocument document, XNamespace bkp) =>
        document.Descendants()
            .Where(e => e.Name.LocalName == "GroupPolicyExtension")
            .FirstOrDefault(e =>
                string.Equals(
                    (string?)e.Attribute(bkp + "ID"),
                    RegistryExtensionId,
                    StringComparison.OrdinalIgnoreCase));

    private static XElement? FindRegistryPolEntry(XDocument document, XNamespace bkp, PolicyHive hive)
    {
        var extension = FindRegistryExtension(document, bkp);

        if (extension is null)
        {
            return null;
        }

        var location = LocationFor(hive);

        return extension.Elements()
            .Where(e => e.Name.LocalName == "FSObjectFile")
            .FirstOrDefault(e =>
                string.Equals(
                    (string?)e.Attribute(bkp + "Location"),
                    location,
                    StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Not observed in the wild — every backup examined already declares the
    /// Registry extension, even when the GPO has no Administrative Template
    /// settings. Handled so an unexpected shape produces a working backup rather
    /// than a crash.
    /// </summary>
    private static XElement CreateRegistryExtension(XDocument document, XNamespace bkp)
    {
        var parent = document.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "GroupPolicyObject")
            ?? document.Root
            ?? throw new GpoBackupException("Backup.xml has no root element.");

        var extension = new XElement(
            parent.Name.Namespace + "GroupPolicyExtension",
            new XAttribute(bkp + "ID", RegistryExtensionId),
            new XAttribute(bkp + "DescName", RegistryExtensionName));

        parent.Add(extension);

        return extension;
    }

    /// <summary>
    /// Builds the absolute SYSVOL path for the hive's registry.pol by reusing the
    /// GPO root already present in the document, rather than reconstructing a UNC
    /// path from a domain name and a GUID.
    /// </summary>
    private static string SourceExpandedPathFor(XDocument document, XNamespace bkp, PolicyHive hive)
    {
        var existing = document.Descendants()
            .Where(e => e.Name.LocalName == "FSObjectFile")
            .Select(e => (string?)e.Attribute(bkp + "SourceExpandedPath"))
            .FirstOrDefault(v => v is not null && GpoSysvolRoot().IsMatch(v));

        if (existing is null)
        {
            throw new GpoBackupException(
                "Backup.xml contains no file reference from which the GPO's SYSVOL path could " +
                "be derived, so a registry.pol declaration cannot be written.");
        }

        var root = GpoSysvolRoot().Match(existing).Groups["root"].Value;

        return $@"{root}{hive}\{GpoBackupFolder.RegistryPolFileName}";
    }
}
