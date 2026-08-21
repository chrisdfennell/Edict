using Edict.Admx;
using Edict.Admx.Model;

namespace Edict.Admx.Tests;

/// <summary>
/// Runs the loader against this machine's real local policy store — several hundred
/// genuine Microsoft ADMX files. Fixtures cannot cover the variety Microsoft ships,
/// and this is the test that catches a schema construct we never anticipated.
///
/// Skipped where there is no local store, so the suite still runs off Windows.
/// </summary>
public class LocalStoreTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly string StorePath = PolicyDefinitionsLoader.LocalStorePath();

    private static bool Available =>
        Directory.Exists(StorePath) && Directory.EnumerateFiles(StorePath, "*.admx").Any();

    private static PolicyCatalog Load() =>
        new PolicyDefinitionsLoader().Load(StorePath, isCentralStore: false);

    [SkippableFact]
    public void Loads_the_whole_local_store()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var catalog = Load();

        // The local store on any supported Windows build carries thousands of
        // settings. A dramatic drop means the loader silently stopped early.
        Assert.True(
            catalog.Policies.Count > 1000,
            $"Expected over 1000 policies, found {catalog.Policies.Count}.");

        Assert.NotEmpty(catalog.Categories);
    }

    [SkippableFact]
    public void No_microsoft_file_fails_to_parse()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var errors = Load().Problems
            .Where(p => p.Severity == CatalogProblemSeverity.Error)
            .ToList();

        Assert.True(
            errors.Count == 0,
            "Files that failed to parse:\n" +
            string.Join("\n", errors.Select(e => $"  {e.File}: {e.Message}")));
    }

    [SkippableFact]
    public void Every_policy_resolves_a_display_name()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var unresolved = Load().Policies
            .Where(p => p.DisplayName.Contains("$(", StringComparison.Ordinal))
            .Take(20)
            .ToList();

        Assert.True(
            unresolved.Count == 0,
            "Policies with unresolved display names:\n" +
            string.Join("\n", unresolved.Select(p => $"  {p.Id} -> {p.DisplayName}")));
    }

    [SkippableFact]
    public void Almost_every_policy_lands_in_a_category()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var uncategorised = Load().Policies
            .Where(p => p.CategoryPath == "(uncategorised)")
            .ToList();

        // Not zero, because Microsoft ships at least one policy whose parent category
        // is defined nowhere: TerminalServer.admx declares AutoSubscription with
        // parentCategory ref="AutoSubscription", and no ADMX file anywhere defines
        // that category. GPMC cannot place it in its tree either.
        //
        // The threshold guards against a systematic regression in reference
        // resolution while tolerating defects in the source data. If this fails,
        // suspect our resolution before assuming Microsoft shipped more of them.
        Assert.True(
            uncategorised.Count < 5,
            $"{uncategorised.Count} policies have no resolvable category, which suggests " +
            "reference resolution is broken rather than the source data being at fault:\n" +
            string.Join("\n", uncategorised.Take(20).Select(p => $"  {p.Id} ({p.SourceFile})")));
    }

    [SkippableFact]
    public void Summarises_what_was_loaded()
    {
        Skip.IfNot(Available, "No local policy store on this machine.");

        var catalog = Load();

        var warnings = catalog.Problems
            .Where(p => p.Severity == CatalogProblemSeverity.Warning)
            .ToList();

        // Not an assertion about correctness — a visible record of the shape of a
        // real store, so a future change that halves the catalogue is obvious.
        output.WriteLine($"store      : {catalog.SourcePath}");
        output.WriteLine($"language   : {catalog.Language}");
        output.WriteLine($"policies   : {catalog.Policies.Count}");
        output.WriteLine($"categories : {catalog.Categories.Count}");
        output.WriteLine($"warnings   : {warnings.Count}");

        foreach (var warning in warnings.Take(10))
        {
            output.WriteLine($"  {warning.File}: {warning.Message}");
        }

        Assert.Contains(catalog.Policies, p => p.Elements.Count > 0);
        Assert.Contains(catalog.Policies, p => p.Class == PolicyClass.Both);
    }
}
