using Edict.Admx.Model;
using Edict.Data;
using Edict.GroupPolicy;
using Edict.Policy;
using Microsoft.Extensions.Options;

namespace Edict.Web.Services;

/// <param name="Security">
/// The GPO's security settings, which Edict reads but does not write. Surfaced so
/// a GPO carrying them says so rather than looking like it holds only the
/// Administrative Templates Edict manages.
/// </param>
public sealed record GpoSettings(
    IReadOnlyList<ResolvedSetting> Machine,
    IReadOnlyList<ResolvedSetting> User,
    IReadOnlyList<RegistryPolEntry> Unrecognised,
    bool CatalogAvailable,
    SecurityTemplate Security)
{
    public int Count => Machine.Count + User.Count;

    public bool IsEmpty => Count == 0 && Unrecognised.Count == 0 && Security.IsEmpty;
}

/// <summary>
/// Reads what a GPO actually configures and turns it into readable settings.
/// </summary>
/// <remarks>
/// <para>
/// Reading a GPO's Administrative Templates means backing it up and reading the
/// <c>registry.pol</c> out of the result: there is no cmdlet that enumerates a
/// GPO's registry values (<c>Get-GPRegistryValue</c> needs a key to look under).
/// The backup is read-only with respect to the domain and is deleted afterwards.
/// </para>
/// <para>
/// The catalogue is held in memory once loaded, because resolving needs every
/// definition — an element can write under a key quite unlike its policy's, so the
/// candidate set cannot be narrowed in advance. It is reloaded when the catalogue
/// is refreshed.
/// </para>
/// </remarks>
public sealed class GpoSettingsReader
{
    private readonly IGroupPolicyGateway _gateway;
    private readonly PolicyCatalogStore _catalog;
    private readonly GpoWriteOptions _options;
    private readonly ILogger<GpoSettingsReader> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IReadOnlyList<PolicyDefinition>? _definitions;
    private DateTimeOffset? _definitionsFrom;

    public GpoSettingsReader(
        IGroupPolicyGateway gateway,
        PolicyCatalogStore catalog,
        IOptions<GpoWriteOptions> options,
        ILogger<GpoSettingsReader> logger)
    {
        _gateway = gateway;
        _catalog = catalog;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<GpoSettings> ReadAsync(
        Guid gpoId,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        var definitions = await GetDefinitionsAsync(cancellationToken).ConfigureAwait(false);

        var path = Path.Combine(
            _options.WorkingDirectory,
            "read",
            $"{Guid.NewGuid():N}");

        Directory.CreateDirectory(path);

        try
        {
            var backup = await _gateway
                .BackupGpoAsync(gpoId, path, $"Edict read of '{displayName}'", cancellationToken)
                .ConfigureAwait(false);

            var folder = GpoBackupFolder.Open(path, backup.BackupId);

            var machineEntries = folder.ReadRegistry(PolicyHive.Machine);
            var userEntries = folder.ReadRegistry(PolicyHive.User);
            var security = folder.ReadSecurityTemplate();

            if (definitions.Count == 0)
            {
                // Without definitions nothing can be named, so the raw values are all
                // there is to show. Saying so beats showing an empty page.
                return new GpoSettings([], [], [.. machineEntries, .. userEntries], false, security);
            }

            var machine = PolicyResolver.Resolve(definitions, machineEntries, PolicyHive.Machine);
            var user = PolicyResolver.Resolve(definitions, userEntries, PolicyHive.User);

            return new GpoSettings(
                machine.Settings,
                user.Settings,
                [.. machine.Unrecognised, .. user.Unrecognised],
                true,
                security);
        }
        finally
        {
            // A read should leave nothing behind. The backups that matter are the
            // ones taken before a write.
            try
            {
                if (Directory.Exists(path))
                {
                    foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }

                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Could not clean up the temporary read at {Path}", path);
            }
        }
    }

    private async Task<IReadOnlyList<PolicyDefinition>> GetDefinitionsAsync(
        CancellationToken cancellationToken)
    {
        var status = await _catalog.GetStatusAsync(cancellationToken).ConfigureAwait(false);

        if (!status.IsPopulated)
        {
            return [];
        }

        if (_definitions is { } cached && _definitionsFrom == status.RefreshedAt)
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_definitions is { } current && _definitionsFrom == status.RefreshedAt)
            {
                return current;
            }

            _definitions = await _catalog.GetAllAsync(cancellationToken).ConfigureAwait(false);
            _definitionsFrom = status.RefreshedAt;

            _logger.LogInformation(
                "Loaded {Count} policy definitions for resolving GPO settings",
                _definitions.Count);

            return _definitions;
        }
        finally
        {
            _gate.Release();
        }
    }
}
