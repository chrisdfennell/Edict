using Edict.Data;
using Edict.GroupPolicy;
using Microsoft.Extensions.Options;

namespace Edict.Web.Services;

/// <summary>
/// Reads the policy definitions once at startup if the catalogue is empty.
/// </summary>
/// <remarks>
/// <para>
/// Refreshing stays a deliberate action — an existing catalogue is never replaced
/// behind the operator's back, because one that changed underneath a staged edit
/// would be worse than a stale one. But an <i>empty</i> catalogue has nothing to
/// protect, and greeting somebody with "the catalog is empty, go and click
/// Refresh" is a poor way to start.
/// </para>
/// <para>
/// It runs in the background so a slow or unreachable Central Store cannot delay
/// the app coming up, and a failure is logged rather than thrown: the catalogue
/// page still offers the button.
/// </para>
/// </remarks>
public sealed class CatalogWarmup : BackgroundService
{
    private readonly PolicyCatalogStore _store;
    private readonly CatalogRefreshService _refresher;
    private readonly GroupPolicyOptions _groupPolicy;
    private readonly ILogger<CatalogWarmup> _logger;

    public CatalogWarmup(
        PolicyCatalogStore store,
        CatalogRefreshService refresher,
        IOptions<GroupPolicyOptions> groupPolicy,
        ILogger<CatalogWarmup> logger)
    {
        _store = store;
        _refresher = refresher;
        _groupPolicy = groupPolicy.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var status = await _store.GetStatusAsync(stoppingToken).ConfigureAwait(false);

            if (status.IsPopulated)
            {
                return;
            }

            _logger.LogInformation("The settings catalog is empty; reading the policy definitions.");

            var domain = _groupPolicy.Domain is { Length: > 0 } configured
                ? configured
                : Environment.GetEnvironmentVariable("USERDNSDOMAIN");

            var catalog = await _refresher.RefreshAsync(domain, stoppingToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Catalog ready: {PolicyCount} settings from {Source}",
                catalog.Policies.Count,
                catalog.SourcePath);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not read the policy definitions at startup. The Settings catalog page " +
                "offers a Refresh button.");
        }
    }
}
