using Edict.GroupPolicy;

namespace Edict.Web.Services;

/// <summary>
/// Holds the last read of every container a GPO can be linked to. Read on demand
/// rather than at startup, because it is only needed when someone is about to link
/// something, and refreshed explicitly after every link change so the counts shown
/// are the domain's and not ours.
/// </summary>
public sealed class ScopeOfManagementStore
{
    private readonly IGroupPolicyGateway _gateway;
    private readonly ILogger<ScopeOfManagementStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ScopeOfManagementStore(IGroupPolicyGateway gateway, ILogger<ScopeOfManagementStore> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public IReadOnlyList<ScopeOfManagement> Scopes { get; private set; } = [];

    /// <summary>The failure from the last read attempt, if it failed.</summary>
    public Exception? Error { get; private set; }

    public bool HasAttempted { get; private set; }

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (HasAttempted)
        {
            return;
        }

        await LoadAsync(force: false, cancellationToken).ConfigureAwait(false);
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) =>
        LoadAsync(force: true, cancellationToken);

    private async Task LoadAsync(bool force, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (!force && HasAttempted)
            {
                return;
            }

            Error = null;
            Scopes = await _gateway.GetScopesOfManagementAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read the containers a GPO can be linked to");
            Error = ex;
            Scopes = [];
        }
        finally
        {
            HasAttempted = true;
            _gate.Release();
        }
    }
}
