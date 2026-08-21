using Edict.GroupPolicy.Models;

namespace Edict.GroupPolicy;

/// <summary>
/// The single seam between Edict and Group Policy. Everything that talks to the
/// domain goes through here so it can be faked in tests, and so that every
/// PowerShell invocation lives in one project.
///
/// Slice 1 is read-only by construction: there is no write method to call.
/// </summary>
public interface IGroupPolicyGateway
{
    /// <summary>Reads every GPO in the domain along with its links and permissions.</summary>
    Task<GpoInventory> GetInventoryAsync(CancellationToken cancellationToken = default);
}
