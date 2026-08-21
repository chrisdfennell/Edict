using Edict.GroupPolicy;
using Edict.GroupPolicy.Models;

namespace Edict.Web.Services;

/// <summary>
/// Holds the last inventory read so navigating between the list and a detail page
/// does not re-query the domain. Refresh is explicit — Edict never silently
/// re-reads and never shows a stale view without saying when it was read.
/// </summary>
public sealed class GpoInventoryStore
{
    private readonly IGroupPolicyGateway _gateway;
    private readonly ILogger<GpoInventoryStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public GpoInventoryStore(IGroupPolicyGateway gateway, ILogger<GpoInventoryStore> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public GpoInventory? Inventory { get; private set; }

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

    public GpoInfo? Find(Guid id) =>
        Inventory?.Gpos.FirstOrDefault(g => g.Id == id);

    private async Task LoadAsync(bool force, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Another circuit may have loaded while we waited.
            if (!force && HasAttempted)
            {
                return;
            }

            Error = null;
            Inventory = await _gateway.GetInventoryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read the GPO inventory");
            Error = ex;
            Inventory = null;
        }
        finally
        {
            HasAttempted = true;
            _gate.Release();
        }
    }
}
