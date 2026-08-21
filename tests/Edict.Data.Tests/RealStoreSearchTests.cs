using Edict.Admx;
using Edict.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Edict.Data.Tests;

/// <summary>
/// The whole slice end to end: read this machine's real policy definitions, cache
/// them, and search. Fixtures prove the mechanics; this proves the feature works
/// at real scale against the files Microsoft actually ships.
/// </summary>
public sealed class RealStoreSearchTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"edict-realstore-test-{Guid.NewGuid():N}.db");

    private ServiceProvider? _provider;
    private PolicyCatalogStore? _store;

    private static string StorePath => PolicyDefinitionsLoader.LocalStorePath();

    private static bool Available =>
        Directory.Exists(StorePath) && Directory.EnumerateFiles(StorePath, "*.admx").Any();

    public async Task InitializeAsync()
    {
        if (!Available)
        {
            return;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<EdictDbContext>(b => b.UseSqlite($"Data Source={_databasePath}"));
        services.AddSingleton<PolicyCatalogStore>();

        _provider = services.BuildServiceProvider();
        _store = _provider.GetRequiredService<PolicyCatalogStore>();

        await _store.InitializeAsync();

        var catalog = new PolicyDefinitionsLoader().Load(StorePath, isCentralStore: false);
        await _store.RefreshAsync(catalog);
    }

    public async Task DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        try
        {
            File.Delete(_databasePath);
        }
        catch (IOException)
        {
        }
    }

    private PolicyCatalogStore Store
    {
        get
        {
            Skip.IfNot(Available, "No local policy store on this machine.");
            return _store!;
        }
    }

    [SkippableFact]
    public async Task Caches_the_whole_real_store()
    {
        var status = await Store.GetStatusAsync();

        Assert.True(status.IsPopulated);
        Assert.True(status.PolicyCount > 1000, $"Only {status.PolicyCount} policies cached.");

        output.WriteLine($"cached {status.PolicyCount} policies, {status.CategoryCount} categories");
    }

    [SkippableTheory]
    // The searches an administrator would actually type, each of which requires a
    // different part of the index to work.
    [InlineData("llmnr")]              // an acronym that appears in explain text
    [InlineData("remote desktop")]     // a phrase in display names
    [InlineData("password")]           // a common word across many settings
    [InlineData("smb")]                // an acronym in names
    [InlineData("autoplay")]           // one word, one obvious answer
    [InlineData("screen saver")]       // two words that must both match
    public async Task Finds_results_for_realistic_searches(string query)
    {
        var results = await Store.SearchAsync(query, take: 20);

        Assert.NotEmpty(results);

        output.WriteLine($"\"{query}\" -> {results.Count} result(s)");
        foreach (var result in results.Take(3))
        {
            output.WriteLine($"    {result.DisplayName}  [{result.CategoryPath}]");
        }
    }

    [SkippableFact]
    public async Task Finds_a_specific_well_known_setting_by_name()
    {
        var results = await Store.SearchAsync("turn off multicast name resolution", take: 10);

        Assert.Contains(
            results,
            r => r.DisplayName.Contains("multicast name resolution", StringComparison.OrdinalIgnoreCase));
    }

    [SkippableFact]
    public async Task Finds_a_setting_by_its_registry_value_name()
    {
        // Working backwards from a registry value seen on a machine is a routine
        // task that GPMC gives no way to do at all.
        var results = await Store.SearchAsync("NoDriveTypeAutoRun", take: 20);

        Assert.NotEmpty(results);
        output.WriteLine(string.Join("\n", results.Take(3).Select(r => $"{r.DisplayName} — {r.RegistryKey}")));
    }

    [SkippableFact]
    public async Task Search_over_the_whole_store_is_fast()
    {
        // Warm up, then measure — the first query pays for connection setup.
        await Store.SearchAsync("password");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        for (var i = 0; i < 20; i++)
        {
            await Store.SearchAsync("password policy", take: 100);
        }

        stopwatch.Stop();
        var perQuery = stopwatch.ElapsedMilliseconds / 20.0;

        output.WriteLine($"{perQuery:F1} ms per query");

        // Search has to feel instant as the operator types. This is a generous
        // ceiling; if it is ever hit, something has gone badly wrong.
        Assert.True(perQuery < 250, $"Search took {perQuery:F1} ms per query.");
    }

    [SkippableFact]
    public async Task Every_result_can_be_opened()
    {
        var results = await Store.SearchAsync("policy", take: 50);

        foreach (var result in results)
        {
            var policy = await Store.GetAsync(result.Id);
            Assert.NotNull(policy);
            Assert.Equal(result.DisplayName, policy.DisplayName);
        }
    }
}
