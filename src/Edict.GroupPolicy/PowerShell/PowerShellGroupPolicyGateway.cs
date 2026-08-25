using Edict.GroupPolicy.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// <see cref="IGroupPolicyGateway"/> over Windows PowerShell 5.1. Deliberately
/// thin: the runner owns the process, the mapper owns interpretation, and this
/// class only wires them together.
/// </summary>
public sealed class PowerShellGroupPolicyGateway : IGroupPolicyGateway
{
    private readonly PowerShellRunner _runner;
    private readonly GroupPolicyOptions _options;
    private readonly ILogger<PowerShellGroupPolicyGateway> _logger;
    private readonly TimeProvider _timeProvider;

    public PowerShellGroupPolicyGateway(
        PowerShellRunner runner,
        IOptions<GroupPolicyOptions> options,
        ILogger<PowerShellGroupPolicyGateway> logger,
        TimeProvider timeProvider)
    {
        _runner = runner;
        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    public async Task<GpoInventory> GetInventoryAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation(
            "Reading GPO inventory for domain '{Domain}'",
            _options.Domain ?? "(machine domain)");

        var json = await _runner.RunAsync(
            "Get-GpoInventory.ps1",
            new Dictionary<string, string?> { ["Domain"] = _options.Domain },
            cancellationToken).ConfigureAwait(false);

        var inventory = InventoryMapper.FromJson(json, _timeProvider.GetUtcNow());

        _logger.LogInformation(
            "Read {GpoCount} GPOs from '{Domain}' with {WarningCount} warnings",
            inventory.Gpos.Count,
            inventory.Domain,
            inventory.Warnings.Count);

        foreach (var warning in inventory.Warnings)
        {
            _logger.LogWarning("Inventory warning: {Warning}", warning);
        }

        return inventory;
    }

    public async Task<GpoBackupRecord> BackupGpoAsync(
        Guid gpoId,
        string path,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Backing up GPO {GpoId} to {Path}", gpoId, path);

        var dto = await RunWriteAsync<BackupResultDto>(
            "Backup",
            new Dictionary<string, string?>
            {
                ["GpoId"] = gpoId.ToString(),
                ["Path"] = path,
                ["Comment"] = comment,
            },
            "Backup-GPO",
            cancellationToken).ConfigureAwait(false);

        if (!Guid.TryParse(dto.BackupId, out var backupId))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.UnexpectedOutput,
                $"Backup-GPO returned an unusable backup id: '{dto.BackupId}'.");
        }

        Guid.TryParse(dto.GpoId, out var backedUpGpoId);

        _logger.LogInformation(
            "Backed up '{DisplayName}' as {BackupId}",
            dto.GpoDisplayName,
            backupId);

        return new GpoBackupRecord(
            backupId,
            backedUpGpoId == Guid.Empty ? gpoId : backedUpGpoId,
            dto.GpoDisplayName ?? string.Empty,
            dto.Path ?? path,
            dto.TakenAt);
    }

    public async Task<GpoInfo> CreateGpoAsync(
        string displayName,
        string? comment = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Creating GPO '{DisplayName}'", displayName);

        var dto = await RunWriteAsync<GpoDto>(
            "Create",
            new Dictionary<string, string?>
            {
                ["DisplayName"] = displayName,
                ["Comment"] = comment,
            },
            "New-GPO",
            cancellationToken).ConfigureAwait(false);

        if (!Guid.TryParse(dto.Id, out var id))
        {
            throw new GroupPolicyException(
                GroupPolicyErrorCategory.UnexpectedOutput,
                $"New-GPO returned an unusable identifier: '{dto.Id}'.");
        }

        _logger.LogInformation("Created GPO '{DisplayName}' as {Id}", dto.DisplayName, id);

        return InventoryMapper.MapSingle(dto, id);
    }

    public async Task ImportGpoAsync(
        Guid backupId,
        string path,
        string targetDisplayName,
        CancellationToken cancellationToken = default)
    {
        // The one call in Edict that changes what a GPO configures.
        _logger.LogWarning(
            "Importing backup {BackupId} from {Path} into '{Target}'. This replaces the target's settings.",
            backupId,
            path,
            targetDisplayName);

        var dto = await RunWriteAsync<ImportResultDto>(
            "Import",
            new Dictionary<string, string?>
            {
                ["BackupId"] = backupId.ToString(),
                ["Path"] = path,
                ["TargetName"] = targetDisplayName,
            },
            "Import-GPO",
            cancellationToken).ConfigureAwait(false);

        _logger.LogInformation("Imported into '{DisplayName}' ({Id})", dto.DisplayName, dto.Id);
    }

    public async Task DeleteGpoAsync(Guid gpoId, CancellationToken cancellationToken = default)
    {
        _logger.LogWarning("Deleting GPO {GpoId}", gpoId);

        await RunWriteAsync<DeleteResultDto>(
            "Delete",
            new Dictionary<string, string?> { ["GpoId"] = gpoId.ToString() },
            "Remove-GPO",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ScopeOfManagement>> GetScopesOfManagementAsync(
        CancellationToken cancellationToken = default)
    {
        var json = await _runner.RunAsync(
            "Get-ScopesOfManagement.ps1",
            new Dictionary<string, string?> { ["Domain"] = _options.Domain },
            cancellationToken).ConfigureAwait(false);

        foreach (var problem in ScopeMapper.ProblemsFromJson(json))
        {
            _logger.LogWarning("Reading containers: {Problem}", problem);
        }

        return ScopeMapper.FromJson(json);
    }

    public async Task LinkGpoAsync(
        Guid gpoId,
        string targetDistinguishedName,
        bool linkEnabled = true,
        bool enforced = false,
        CancellationToken cancellationToken = default)
    {
        // The moment a GPO starts applying to real machines.
        _logger.LogWarning(
            "Linking GPO {GpoId} to {Target} (enabled: {Enabled}, enforced: {Enforced})",
            gpoId,
            targetDistinguishedName,
            linkEnabled,
            enforced);

        await RunWriteAsync<LinkResultDto>(
            "Link",
            new Dictionary<string, string?>
            {
                ["GpoId"] = gpoId.ToString(),
                ["Target"] = targetDistinguishedName,
                ["LinkEnabled"] = linkEnabled ? "Yes" : "No",
                ["Enforced"] = enforced ? "Yes" : "No",
            },
            "New-GPLink",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateGpoLinkAsync(
        Guid gpoId,
        string targetDistinguishedName,
        bool linkEnabled,
        bool enforced,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning(
            "Changing the link from GPO {GpoId} to {Target} (enabled: {Enabled}, enforced: {Enforced})",
            gpoId,
            targetDistinguishedName,
            linkEnabled,
            enforced);

        await RunWriteAsync<LinkResultDto>(
            "UpdateLink",
            new Dictionary<string, string?>
            {
                ["GpoId"] = gpoId.ToString(),
                ["Target"] = targetDistinguishedName,
                ["LinkEnabled"] = linkEnabled ? "Yes" : "No",
                ["Enforced"] = enforced ? "Yes" : "No",
            },
            "Set-GPLink",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task UnlinkGpoAsync(
        Guid gpoId,
        string targetDistinguishedName,
        CancellationToken cancellationToken = default)
    {
        _logger.LogWarning(
            "Unlinking GPO {GpoId} from {Target}; it will stop applying there",
            gpoId,
            targetDistinguishedName);

        await RunWriteAsync<LinkResultDto>(
            "Unlink",
            new Dictionary<string, string?>
            {
                ["GpoId"] = gpoId.ToString(),
                ["Target"] = targetDistinguishedName,
            },
            "Remove-GPLink",
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Models.WmiFilterDefinition>> GetWmiFiltersAsync(
        CancellationToken cancellationToken = default)
    {
        var json = await _runner.RunAsync(
            "Get-WmiFilters.ps1",
            new Dictionary<string, string?> { ["Domain"] = _options.Domain },
            cancellationToken).ConfigureAwait(false);

        foreach (var problem in WmiFilterMapper.ProblemsFromJson(json))
        {
            _logger.LogWarning("Reading WMI filters: {Problem}", problem);
        }

        return WmiFilterMapper.FromJson(json);
    }

    public async Task<string?> SetWmiFilterAsync(
        Guid gpoId,
        Guid? filterId,
        CancellationToken cancellationToken = default)
    {
        // Changing a WMI filter changes where an already-linked GPO applies, which
        // is as consequential as the link itself and just as invisible afterwards.
        _logger.LogWarning(
            "Setting the WMI filter on GPO {GpoId} to {Filter}",
            gpoId,
            filterId?.ToString() ?? "(none)");

        var result = await RunWriteAsync<WmiFilterResultDto>(
            "SetWmiFilter",
            new Dictionary<string, string?>
            {
                ["GpoId"] = gpoId.ToString(),
                ["FilterId"] = filterId?.ToString("B"),
            },
            "Setting the WMI filter",
            cancellationToken).ConfigureAwait(false);

        return NullIfBlank(result.FilterName);
    }

    public async Task<PrincipalSearchResult> FindPrincipalsAsync(
        string term,
        CancellationToken cancellationToken = default)
    {
        var json = await _runner.RunAsync(
            "Find-Principal.ps1",
            new Dictionary<string, string?>
            {
                ["Domain"] = _options.Domain,
                ["Term"] = term,
            },
            cancellationToken).ConfigureAwait(false);

        return PrincipalMapper.FromJson(json);
    }

    public async Task<GpoPermissionResult> SetGpoPermissionAsync(
        Guid gpoId,
        string trusteeName,
        Models.TrusteeType trusteeType,
        GpoPermissionLevel level,
        CancellationToken cancellationToken = default)
    {
        // Changing who a GPO applies to is as consequential as linking it, and just
        // as invisible afterwards if it goes wrong.
        _logger.LogWarning(
            "Setting {Trustee} ({TrusteeType}) to {Level} on GPO {GpoId}",
            trusteeName,
            trusteeType,
            level,
            gpoId);

        var result = await RunWriteAsync<PermissionResultDto>(
            "SetPermission",
            new Dictionary<string, string?>
            {
                ["GpoId"] = gpoId.ToString(),
                ["TrusteeName"] = trusteeName,
                ["TrusteeType"] = trusteeType.ToString(),
                ["PermissionLevel"] = level switch
                {
                    GpoPermissionLevel.Apply => "GpoApply",
                    GpoPermissionLevel.Read => "GpoRead",
                    _ => "None",
                },
            },
            "Set-GPPermission",
            cancellationToken).ConfigureAwait(false);

        if (result.PermissionError is { Length: > 0 } readBackError)
        {
            _logger.LogWarning(
                "The permission change on {GpoId} succeeded but could not be read back: {Error}",
                gpoId,
                readBackError);
        }

        return new GpoPermissionResult(
            [.. result.Permissions.Select(InventoryMapper.MapPermission)],
            NullIfBlank(result.PermissionError));
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private async Task<T> RunWriteAsync<T>(
        string operation,
        Dictionary<string, string?> parameters,
        string what,
        CancellationToken cancellationToken)
    {
        parameters["Operation"] = operation;
        parameters["Domain"] = _options.Domain;

        var json = await _runner.RunAsync("Invoke-GpoWrite.ps1", parameters, cancellationToken)
            .ConfigureAwait(false);

        return ScriptEnvelopeReader.Read<T>(json, what);
    }
}
