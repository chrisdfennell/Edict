using Edict.Admx.Model;
using Edict.GroupPolicy;
using Edict.Policy;

namespace Edict.Web.Services;

/// <summary>Where a change set is headed: an existing GPO, or one to be created.</summary>
public sealed record EditTarget(Guid? GpoId, string DisplayName)
{
    public bool IsNew => GpoId is null;

    public static EditTarget Existing(Guid id, string displayName) => new(id, displayName);

    public static EditTarget New(string displayName) => new(null, displayName);
}

/// <summary>
/// The change set being built, held across pages so a setting can be staged from
/// the catalog and reviewed on the change-set page.
/// </summary>
/// <remarks>
/// A singleton, because Edict serves exactly one administrator (DECISIONS.md D12)
/// and a change set that vanished on navigation would be useless. It is deliberately
/// not persisted: an unapplied change set should not survive a restart, because the
/// GPO it was composed against may have moved on.
/// </remarks>
public sealed class PolicyEditSession
{
    private readonly ILogger<PolicyEditSession> _logger;

    public PolicyEditSession(ILogger<PolicyEditSession> logger) => _logger = logger;

    public PolicyChangeSet ChangeSet { get; } = new();

    public EditTarget? Target { get; private set; }

    /// <summary>The prepared write, once previewed. Cleared whenever the set changes.</summary>
    public PendingPolicyWrite? Pending { get; private set; }

    /// <summary>The outcome of the last apply, kept so the page can report it.</summary>
    public PolicyWriteResult? LastResult { get; private set; }

    public Exception? LastError { get; private set; }

    public event Action? Changed;

    public bool HasWork => Target is not null && !ChangeSet.IsEmpty;

    public void SetTarget(EditTarget? target)
    {
        Target = target;

        // The preview was computed against a specific GPO; pointing at another one
        // invalidates it.
        Pending = null;
        LastResult = null;

        Notify();
    }

    public void Stage(PolicyDefinition policy, PolicySelection selection)
    {
        ChangeSet.Stage(policy, selection);
        Invalidate();
    }

    public void Unstage(string policyId)
    {
        if (ChangeSet.Unstage(policyId))
        {
            Invalidate();
        }
    }

    public void Clear()
    {
        ChangeSet.Clear();
        Target = null;
        Pending = null;
        LastResult = null;
        LastError = null;

        Notify();
    }

    public void SetPending(PendingPolicyWrite? pending)
    {
        Pending = pending;
        LastError = null;
        Notify();
    }

    public void SetResult(PolicyWriteResult result)
    {
        LastResult = result;
        LastError = null;

        _logger.LogInformation(
            "Applied {Count} change(s) to '{DisplayName}'",
            result.Applied.Count,
            result.GpoDisplayName);

        // The change set has been written; keeping it staged would invite applying
        // it twice.
        ChangeSet.Clear();
        Pending = null;

        Notify();
    }

    public void SetError(Exception error)
    {
        LastError = error;
        Notify();
    }

    /// <summary>
    /// Any edit to the set makes an existing preview stale. Discarding it forces a
    /// fresh preview before anything can be applied, which is the point of the
    /// preview step.
    /// </summary>
    private void Invalidate()
    {
        Pending = null;
        LastResult = null;
        Notify();
    }

    private void Notify() => Changed?.Invoke();
}
