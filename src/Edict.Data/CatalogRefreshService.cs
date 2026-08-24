using Edict.Admx;
using Edict.Admx.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Edict.Data;

public sealed class CatalogOptions
{
    public const string SectionName = "Catalog";

    /// <summary>
    /// Where the cache lives. Defaults to ProgramData so the service account can
    /// write it and it survives an upgrade that replaces the install folder.
    /// </summary>
    public string DatabasePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Edict",
        "catalog.db");

    /// <summary>ADML language to prefer. Falls back to en-US, then anything present.</summary>
    public string Language { get; set; } = "en-US";

    /// <summary>
    /// Overrides store discovery. Empty means "Central Store if the domain has one,
    /// otherwise this machine's local store".
    /// </summary>
    public string? StorePathOverride { get; set; }
}

/// <summary>
/// Reads the policy definitions store and replaces the cached catalogue.
///
/// Refresh is explicit rather than automatic: re-reading several hundred files is
/// not something to do behind the operator's back, and a catalogue that silently
/// changes underneath a staged edit would be worse than a stale one.
/// </summary>
public sealed class CatalogRefreshService
{
    private readonly PolicyCatalogStore _store;
    private readonly PolicyDefinitionsLoader _loader;
    private readonly CatalogOptions _options;
    private readonly ILogger<CatalogRefreshService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>True while definitions are being read, so the UI can say so.</summary>
    public bool IsRefreshing { get; private set; }

    /// <summary>Why the last refresh failed, if it did.</summary>
    public Exception? LastError { get; private set; }

    /// <summary>Raised when refreshing starts or finishes.</summary>
    public event Action? Changed;

    public CatalogRefreshService(
        PolicyCatalogStore store,
        PolicyDefinitionsLoader loader,
        IOptions<CatalogOptions> options,
        ILogger<CatalogRefreshService> logger)
    {
        _store = store;
        _loader = loader;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Where the catalogue would be read from, without reading it.</summary>
    public string DescribeSource(string? domain)
    {
        if (!string.IsNullOrWhiteSpace(_options.StorePathOverride))
        {
            return _options.StorePathOverride;
        }

        return _loader.ResolveStorePath(domain, out _);
    }

    public async Task<PolicyCatalog> RefreshAsync(string? domain, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);

        IsRefreshing = true;
        LastError = null;
        Changed?.Invoke();

        try
        {
            string storePath;
            bool isCentralStore;

            if (!string.IsNullOrWhiteSpace(_options.StorePathOverride))
            {
                storePath = _options.StorePathOverride;
                isCentralStore = false;
                _logger.LogInformation("Using configured store override {Path}", storePath);
            }
            else
            {
                storePath = _loader.ResolveStorePath(domain, out isCentralStore);
            }

            var catalog = _loader.Load(storePath, isCentralStore, _options.Language);

            await _store.RefreshAsync(catalog, cancellationToken);

            return catalog;
        }
        catch (Exception ex)
        {
            LastError = ex;
            throw;
        }
        finally
        {
            IsRefreshing = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }
}
