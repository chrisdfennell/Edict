using Edict.Admx.Model;
using Edict.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Edict.Data.Tests;

public sealed class PolicyCatalogStoreTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"edict-catalog-test-{Guid.NewGuid():N}.db");

    private ServiceProvider _provider = null!;
    private PolicyCatalogStore _store = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<EdictDbContext>(b => b.UseSqlite($"Data Source={_databasePath}"));
        services.AddSingleton<PolicyCatalogStore>();

        _provider = services.BuildServiceProvider();
        _store = _provider.GetRequiredService<PolicyCatalogStore>();

        await _store.InitializeAsync();
        await _store.RefreshAsync(SampleCatalog());
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        try
        {
            File.Delete(_databasePath);
        }
        catch (IOException)
        {
            // A leftover temp file is not worth failing a test run over.
        }
    }

    private static PolicyDefinition Policy(
        string name,
        string displayName,
        string categoryPath,
        PolicyClass policyClass = PolicyClass.Machine,
        string? explainText = null,
        string? valueName = null,
        IReadOnlyList<PolicyElement>? elements = null) => new()
        {
            Id = $"Test.Policies:{name}",
            Name = name,
            Namespace = "Test.Policies",
            DisplayName = displayName,
            ExplainText = explainText,
            CategoryPath = categoryPath,
            SupportedOn = "At least Windows 10",
            Class = policyClass,
            RegistryKey = @"Software\Policies\Test",
            ValueName = valueName ?? name,
            SourceFile = "Test.admx",
            Elements = elements ?? [],
        };

    private static PolicyCatalog SampleCatalog() => new()
    {
        SourcePath = @"C:\Test\PolicyDefinitions",
        IsCentralStore = true,
        Language = "en-US",
        Problems =
        [
            new CatalogProblem(CatalogProblemSeverity.Warning, "Test.admx", "a warning"),
            new CatalogProblem(CatalogProblemSeverity.Error, "Bad.admx", "an error"),
        ],
        Categories =
        [
            new PolicyCategory
            {
                Id = "Test.Policies:Network",
                Name = "Network",
                Namespace = "Test.Policies",
                DisplayName = "Network",
                Path = "Network",
            },
            new PolicyCategory
            {
                Id = "Test.Policies:Empty",
                Name = "Empty",
                Namespace = "Test.Policies",
                DisplayName = "Empty",
                Path = "Empty",
            },
        ],
        Policies =
        [
            Policy(
                "TurnOffLlmnr",
                "Turn off multicast name resolution",
                "Network",
                explainText: "Specifies that link local multicast name resolution LLMNR is disabled on client computers."),

            Policy(
                "NoEncryptOnMove",
                "Do not automatically encrypt files moved to encrypted folders",
                "System",
                explainText: "Prevents Explorer from encrypting files that are moved into an encrypted folder."),

            Policy(
                "RemoteDesktopSecurity",
                "Require secure RDP connections",
                "Network",
                policyClass: PolicyClass.Both,
                explainText: "Controls whether the remote desktop host requires a secure connection."),

            Policy(
                "UserOnlySetting",
                "A user-side setting",
                "Network",
                policyClass: PolicyClass.User,
                explainText: "Mentions multicast only in passing."),

            Policy(
                "WithElements",
                "Setting that has elements",
                "Network",
                elements:
                [
                    new PolicyElement
                    {
                        Id = "Choice",
                        Kind = PolicyElementKind.Enum,
                        Label = "Pick one",
                        ValueName = "ChoiceValue",
                        Options = [new PolicyEnumOption("First", RegistryValue.Number(1), [])],
                    },
                ]),
        ],
    };

    private static string[] Ids(IEnumerable<PolicySearchResult> results) =>
        results.Select(r => r.Id.Split(':')[1]).ToArray();

    [Fact]
    public async Task An_empty_query_lists_everything_alphabetically()
    {
        var results = await _store.SearchAsync(null);

        Assert.Equal(5, results.Count);
        Assert.Equal(
            results.Select(r => r.DisplayName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase),
            results.Select(r => r.DisplayName));
    }

    [Fact]
    public async Task Finds_a_policy_by_words_in_its_display_name()
    {
        var results = await _store.SearchAsync("multicast name resolution");

        Assert.Contains("TurnOffLlmnr", Ids(results));
    }

    [Fact]
    public async Task Finds_a_policy_by_words_only_in_its_explain_text()
    {
        // This is the search GPMC cannot do, and the reason this slice exists.
        var results = await _store.SearchAsync("LLMNR");

        Assert.Contains("TurnOffLlmnr", Ids(results));
    }

    [Fact]
    public async Task Finds_a_policy_by_part_of_its_internal_name()
    {
        // "encrypt" is not a token of "NoEncryptOnMove"; the keyword index makes it one.
        var results = await _store.SearchAsync("encrypt");

        Assert.Contains("NoEncryptOnMove", Ids(results));
    }

    [Fact]
    public async Task Ranks_a_display_name_match_above_an_explain_text_mention()
    {
        var results = await _store.SearchAsync("multicast");
        var ids = Ids(results);

        Assert.Contains("TurnOffLlmnr", ids);
        Assert.Contains("UserOnlySetting", ids);

        // Both mention "multicast", but only one has it in the name.
        Assert.Equal("TurnOffLlmnr", ids[0]);
    }

    [Fact]
    public async Task Matches_a_prefix_as_the_operator_types()
    {
        var results = await _store.SearchAsync("multicas");

        Assert.Contains("TurnOffLlmnr", Ids(results));
    }

    [Fact]
    public async Task Filters_by_category()
    {
        var results = await _store.SearchAsync(null, categoryPath: "Network");

        Assert.Equal(4, results.Count);
        Assert.DoesNotContain("NoEncryptOnMove", Ids(results));
    }

    [Fact]
    public async Task Filtering_by_machine_includes_policies_defined_for_both()
    {
        var results = await _store.SearchAsync(null, policyClass: "Machine");
        var ids = Ids(results);

        // A "Both" policy is offered under either half. Excluding it would silently
        // hide a third of the real catalogue.
        Assert.Contains("RemoteDesktopSecurity", ids);
        Assert.DoesNotContain("UserOnlySetting", ids);
    }

    [Fact]
    public async Task Filtering_by_user_includes_policies_defined_for_both()
    {
        var ids = Ids(await _store.SearchAsync(null, policyClass: "User"));

        Assert.Contains("RemoteDesktopSecurity", ids);
        Assert.Contains("UserOnlySetting", ids);
        Assert.DoesNotContain("TurnOffLlmnr", ids);
    }

    [Fact]
    public async Task Combines_a_query_with_a_filter()
    {
        var results = await _store.SearchAsync("multicast", policyClass: "User");

        Assert.Equal(["UserOnlySetting"], Ids(results));
    }

    [Fact]
    public async Task Respects_the_result_limit()
    {
        var results = await _store.SearchAsync(null, take: 2);

        Assert.Equal(2, results.Count);
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("AND OR NOT")]
    [InlineData("a* * *")]
    [InlineData("(unbalanced")]
    [InlineData("^caret")]
    public async Task Fts_syntax_in_a_query_does_not_throw(string query)
    {
        // A search box that throws on a quote character is a search box nobody trusts.
        var results = await _store.SearchAsync(query);

        Assert.NotNull(results);
    }

    [Fact]
    public async Task Returns_a_snippet_of_matching_explain_text()
    {
        var result = (await _store.SearchAsync("LLMNR")).First(r => r.Id.EndsWith("TurnOffLlmnr", StringComparison.Ordinal));

        Assert.NotNull(result.ExplainSnippet);
        Assert.Contains("LLMNR", result.ExplainSnippet, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Gets_full_detail_including_elements()
    {
        var policy = await _store.GetAsync("Test.Policies:WithElements");

        Assert.NotNull(policy);
        Assert.Equal("Setting that has elements", policy.DisplayName);

        var element = Assert.Single(policy.Elements);
        Assert.Equal(PolicyElementKind.Enum, element.Kind);
        Assert.Equal("Pick one", element.Label);

        var option = Assert.Single(element.Options);
        Assert.Equal(1, option.Value.NumberValue);
    }

    [Fact]
    public async Task Getting_an_unknown_policy_returns_null()
    {
        Assert.Null(await _store.GetAsync("Test.Policies:NotThere"));
    }

    [Fact]
    public async Task Reports_status_including_problems()
    {
        var status = await _store.GetStatusAsync();

        Assert.True(status.IsPopulated);
        Assert.Equal(5, status.PolicyCount);
        Assert.Equal(2, status.CategoryCount);
        Assert.True(status.IsCentralStore);
        Assert.Equal("en-US", status.Language);
        Assert.Equal(@"C:\Test\PolicyDefinitions", status.SourcePath);
        Assert.Equal(2, status.Problems.Count);
        Assert.Contains(status.Problems, p => p.Severity == CatalogProblemSeverity.Error);
    }

    [Fact]
    public async Task Only_categories_holding_policies_are_listed()
    {
        var categories = await _store.GetCategoriesAsync();

        Assert.Contains(categories, c => c.Path == "Network");
        Assert.DoesNotContain(categories, c => c.Path == "Empty");
        Assert.Equal(4, categories.Single(c => c.Path == "Network").PolicyCount);
    }

    [Fact]
    public async Task Refreshing_replaces_rather_than_accumulates()
    {
        await _store.RefreshAsync(new PolicyCatalog
        {
            SourcePath = @"C:\Other",
            IsCentralStore = false,
            Language = "en-GB",
            Problems = [],
            Categories = [],
            Policies = [Policy("OnlySurvivor", "The only one left", "Somewhere")],
        });

        var results = await _store.SearchAsync(null);

        Assert.Equal(["OnlySurvivor"], Ids(results));

        // The stale index must go with it, or deleted settings keep appearing.
        Assert.Empty(await _store.SearchAsync("multicast"));

        var status = await _store.GetStatusAsync();
        Assert.Equal(@"C:\Other", status.SourcePath);
        Assert.False(status.IsCentralStore);
    }
}
