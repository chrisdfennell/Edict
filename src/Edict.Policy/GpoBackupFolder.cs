using System.Text.RegularExpressions;

namespace Edict.Policy;

/// <summary>Which half of a GPO a setting belongs to.</summary>
public enum PolicyHive
{
    Machine,
    User,
}

/// <summary>
/// A GPO backup folder as produced by <c>Backup-GPO</c>.
/// </summary>
/// <remarks>
/// <para>The structure, confirmed by capturing a real backup:</para>
/// <code>
/// &lt;root&gt;\manifest.xml                                      (hidden)
/// &lt;root&gt;\{backup-id}\Backup.xml
/// &lt;root&gt;\{backup-id}\bkupInfo.xml                           (hidden)
/// &lt;root&gt;\{backup-id}\gpreport.xml
/// &lt;root&gt;\{backup-id}\DomainSysvol\GPO\GPO.cmt
/// &lt;root&gt;\{backup-id}\DomainSysvol\GPO\Machine\registry.pol
/// &lt;root&gt;\{backup-id}\DomainSysvol\GPO\User\registry.pol
/// </code>
/// <para>
/// Edict reads and replaces <c>registry.pol</c> and nothing else. The XML files
/// are Microsoft's output and are carried through untouched — see DECISIONS.md
/// D20 for why we never author them.
/// </para>
/// </remarks>
public sealed partial class GpoBackupFolder
{
    public const string ManifestFileName = "manifest.xml";
    public const string BackupFileName = "Backup.xml";
    public const string RegistryPolFileName = "registry.pol";

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex BackupFolderName();

    private GpoBackupFolder(string rootPath, string backupPath, Guid backupId)
    {
        RootPath = rootPath;
        BackupPath = backupPath;
        BackupId = backupId;
    }

    /// <summary>The path handed to <c>Backup-GPO -Path</c>, which holds manifest.xml.</summary>
    public string RootPath { get; }

    /// <summary>The <c>{backup-id}</c> folder inside the root.</summary>
    public string BackupPath { get; }

    /// <summary>The identifier <c>Import-GPO -BackupId</c> expects.</summary>
    public Guid BackupId { get; }

    public string ManifestPath => Path.Combine(RootPath, ManifestFileName);

    public string SysvolPath => Path.Combine(BackupPath, "DomainSysvol", "GPO");

    public string RegistryPolPath(PolicyHive hive) =>
        Path.Combine(SysvolPath, hive.ToString(), RegistryPolFileName);

    public bool HasRegistryPol(PolicyHive hive) => File.Exists(RegistryPolPath(hive));

    /// <summary>
    /// Where security settings live inside a backup. Machine only: there is no user
    /// equivalent.
    /// </summary>
    public string SecurityTemplatePath =>
        Path.Combine(SysvolPath, "Machine", "Microsoft", "Windows NT", "SecEdit", "GptTmpl.inf");

    public bool HasSecurityTemplate => File.Exists(SecurityTemplatePath);

    /// <summary>
    /// Reads the GPO's security settings, or an empty template when it has none.
    /// </summary>
    /// <remarks>
    /// Edict reads these but does not write them. An import declares only
    /// registry.pol (D22), so a GPO's security settings survive a write untouched —
    /// and showing them is how the operator knows they are there.
    /// </remarks>
    public SecurityTemplate ReadSecurityTemplate() =>
        HasSecurityTemplate
            ? SecurityTemplateFile.Parse(File.ReadAllBytes(SecurityTemplatePath))
            : SecurityTemplate.Empty;

    /// <summary>
    /// Opens the single backup inside <paramref name="rootPath"/>. A root holding
    /// more than one backup is ambiguous and is rejected rather than guessed at.
    /// </summary>
    public static GpoBackupFolder Open(string rootPath, Guid? backupId = null)
    {
        if (!Directory.Exists(rootPath))
        {
            throw new GpoBackupException($"There is no backup folder at '{rootPath}'.");
        }

        var candidates = Directory.EnumerateDirectories(rootPath)
            .Where(d => BackupFolderName().IsMatch(Path.GetFileName(d)))
            .ToList();

        if (candidates.Count == 0)
        {
            throw new GpoBackupException(
                $"'{rootPath}' contains no {{backup-id}} folder, so it is not a GPO backup.");
        }

        string chosen;

        if (backupId is { } wanted)
        {
            chosen = candidates.FirstOrDefault(
                    d => Guid.TryParse(Path.GetFileName(d), out var id) && id == wanted)
                ?? throw new GpoBackupException(
                    $"'{rootPath}' contains no backup with id {wanted:B}.");
        }
        else if (candidates.Count > 1)
        {
            throw new GpoBackupException(
                $"'{rootPath}' contains {candidates.Count} backups. Say which one is wanted.");
        }
        else
        {
            chosen = candidates[0];
        }

        var folderName = Path.GetFileName(chosen);

        if (!Guid.TryParse(folderName, out var parsedId))
        {
            throw new GpoBackupException($"'{folderName}' is not a usable backup identifier.");
        }

        var folder = new GpoBackupFolder(rootPath, chosen, parsedId);
        folder.Validate();

        return folder;
    }

    /// <summary>
    /// Checks the files <c>Import-GPO</c> depends on are present. A missing manifest
    /// is the specific failure a copy that skipped hidden files would produce, so it
    /// is named rather than reported as a generic problem. See DECISIONS.md D21.
    /// </summary>
    public void Validate()
    {
        if (!File.Exists(ManifestPath))
        {
            throw new GpoBackupException(
                $"'{RootPath}' has no {ManifestFileName}. It is a hidden file, so the most " +
                "likely cause is a copy that skipped hidden files. Import-GPO will not accept " +
                "this folder.");
        }

        var backupXml = Path.Combine(BackupPath, BackupFileName);

        if (!File.Exists(backupXml))
        {
            throw new GpoBackupException($"'{BackupPath}' has no {BackupFileName}.");
        }
    }

    public IReadOnlyList<RegistryPolEntry> ReadRegistry(PolicyHive hive)
    {
        var path = RegistryPolPath(hive);

        // A GPO that configures nothing on one side simply has no file there.
        return File.Exists(path) ? RegistryPolFile.ReadFile(path) : [];
    }

    /// <summary>
    /// Replaces one half's Administrative Template settings. An empty set removes
    /// the file rather than writing an empty one, which is what Backup-GPO does for
    /// a GPO with no settings on that side.
    /// </summary>
    /// <remarks>
    /// The manifest is kept in step with the file. Import-GPO copies what Backup.xml
    /// declares rather than what is present in the folder, so writing the file alone
    /// produces an import that silently does nothing. See DECISIONS.md D22.
    /// </remarks>
    public void WriteRegistry(PolicyHive hive, IReadOnlyList<RegistryPolEntry> entries)
    {
        var path = RegistryPolPath(hive);
        var manifest = Path.Combine(BackupPath, BackupFileName);

        if (entries.Count == 0)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            BackupManifest.RemoveRegistryPolDeclaration(manifest, hive);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RegistryPolFile.WriteFile(path, entries);

        BackupManifest.EnsureRegistryPolDeclared(manifest, hive);
    }

    /// <summary>True when Backup.xml declares this hive's registry.pol.</summary>
    public bool DeclaresRegistryPol(PolicyHive hive) =>
        BackupManifest.DeclaresRegistryPol(Path.Combine(BackupPath, BackupFileName), hive);

    /// <summary>
    /// Copies a backup folder so it can be modified without touching the original.
    /// </summary>
    /// <remarks>
    /// The copy walks the directory tree rather than an enumeration that could omit
    /// hidden entries: <c>manifest.xml</c> and <c>bkupInfo.xml</c> are both hidden,
    /// and a backup missing its manifest is one Import-GPO rejects. The result is
    /// validated before it is returned.
    /// </remarks>
    public GpoBackupFolder CopyTo(string destinationRoot)
    {
        if (Directory.Exists(destinationRoot)
            && Directory.EnumerateFileSystemEntries(destinationRoot).Any())
        {
            throw new GpoBackupException(
                $"'{destinationRoot}' already exists and is not empty. Refusing to merge into it.");
        }

        CopyDirectory(RootPath, destinationRoot);

        return Open(destinationRoot, BackupId);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);

        // Directory.EnumerateFiles includes hidden files, unlike PowerShell's
        // Get-ChildItem without -Force. A test asserts this stays true.
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var target = Path.Combine(destination, Path.GetFileName(file));

            // Windows refuses to overwrite a hidden or read-only file, and both
            // manifest.xml and bkupInfo.xml are hidden. Clear the attributes first
            // or the copy fails with an access-denied error that reads like a
            // permissions problem and is not one.
            if (File.Exists(target))
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }

            File.Copy(file, target, overwrite: true);

            // Keep hidden — that is how Backup-GPO leaves it — but drop read-only
            // so the copy stays modifiable.
            var attributes = File.GetAttributes(target);

            if (attributes.HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(target, attributes & ~FileAttributes.ReadOnly);
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }
}

public sealed class GpoBackupException(string message) : Exception(message);
