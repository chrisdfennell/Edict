using Edict.Policy;

namespace Edict.Web.Services;

public sealed record IndexProgress(int Done, int Total, string Current);

/// <summary>A GPO that could not be read, and why.</summary>
public sealed record IndexFailure(Guid GpoId, string DisplayName, string Reason);

/// <summary>
/// Reads what every GPO in the domain configures and holds it so it can be
/// searched across.
/// </summary>
/// <remarks>
/// <para>
/// This is the gathering half. The questions asked of it — which GPO sets a thing,
/// what two GPOs disagree about — are answered by <see cref="SettingsAnalysis"/>,
/// which is pure and tested without a domain.
/// </para>
/// <para>
/// Building is expensive and never automatic. Reading one GPO's Administrative
/// Templates means backing it up (see <see cref="GpoSettingsReader"/>), so an index
/// of the whole domain is one backup per GPO. It happens when the operator asks,
/// reports progress while it runs, and records when it was built so nobody reads a
/// stale answer as a current one.
/// </para>
/// </remarks>
public sealed class GpoSettingsIndex
{
    private readonly GpoInventoryStore _inventory;
    private readonly GpoSettingsReader _reader;
    private readonly ILogger<GpoSettingsIndex> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private List<GpoSettingsSnapshot> _snapshots = [];

    public GpoSettingsIndex(
        GpoInventoryStore inventory,
        GpoSettingsReader reader,
        ILogger<GpoSettingsIndex> logger)
    {
        _inventory = inventory;
        _reader = reader;
        _logger = logger;
    }

    public bool IsBuilt { get; private set; }

    public DateTimeOffset? BuiltAt { get; private set; }

    public int GpoCount => _snapshots.Count;

    public IReadOnlyList<IndexFailure> Failures { get; private set; } = [];

    public async Task BuildAsync(
        IProgress<IndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            await _inventory.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

            var gpos = _inventory.Inventory?.Gpos ?? [];
            var snapshots = new List<GpoSettingsSnapshot>();
            var failures = new List<IndexFailure>();
            var done = 0;

            foreach (var gpo in gpos)
            {
                cancellationToken.ThrowIfCancellationRequested();

                progress?.Report(new IndexProgress(done, gpos.Count, gpo.DisplayName));

                try
                {
                    var settings = await _reader
                        .ReadAsync(gpo.Id, gpo.DisplayName, cancellationToken)
                        .ConfigureAwait(false);

                    snapshots.Add(new GpoSettingsSnapshot(
                        gpo.Id,
                        gpo.DisplayName,
                        [.. settings.Machine, .. settings.User],
                        settings.Unrecognised));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One unreadable GPO must not lose the others. It is recorded so
                    // the index can say it is incomplete rather than look whole.
                    _logger.LogWarning(ex, "Could not read '{DisplayName}' for the index", gpo.DisplayName);
                    failures.Add(new IndexFailure(gpo.Id, gpo.DisplayName, ex.Message));
                }

                done++;
                progress?.Report(new IndexProgress(done, gpos.Count, gpo.DisplayName));
            }

            _snapshots = snapshots;
            Failures = failures;
            BuiltAt = DateTimeOffset.Now;
            IsBuilt = true;

            _logger.LogInformation(
                "Indexed {Count} GPO(s), {Failed} unreadable",
                snapshots.Count,
                failures.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<SettingUse> AllUses() => SettingsAnalysis.AllUses(_snapshots);

    public IReadOnlyList<SettingUse> WhereConfigured(string policyId) =>
        SettingsAnalysis.WhereConfigured(_snapshots, policyId);

    public IReadOnlyList<DuplicatedSetting> Duplicated() => SettingsAnalysis.Duplicated(_snapshots);

    public IReadOnlyList<ValueConflict> Conflicts() => SettingsAnalysis.Conflicts(_snapshots);
}
