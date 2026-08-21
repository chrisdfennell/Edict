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
}
