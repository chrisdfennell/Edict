using Edict.GroupPolicy.Models;
using Edict.GroupPolicy.PowerShell;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// A WMI filter decides where an already-linked GPO actually applies, so showing
/// the wrong query beside a filter's name would be worse than showing none.
/// </summary>
public class WmiFilterMapperTests
{
    private static IReadOnlyList<WmiFilterDefinition> Load() =>
        WmiFilterMapper.FromJson(Fixtures.Read("wmifilters-ok.json"));

    private static WmiFilterDefinition Find(string name) =>
        Load().Single(f => f.Name == name);

    [Fact]
    public void Reads_every_filter_with_a_usable_identifier()
    {
        // Four of the five: one has an identifier that will not parse, and a filter
        // that cannot be named to the directory cannot be assigned.
        Assert.Equal(4, Load().Count);
        Assert.DoesNotContain(Load(), f => f.Name == "Unusable");
    }

    [Fact]
    public void Sorts_by_name()
    {
        Assert.Equal(
            ["Anything at all", "Laptops with a battery", "Name has a semicolon in the query",
             "Workstations only"],
            Load().Select(f => f.Name));
    }

    [Fact]
    public void Pulls_the_query_out_of_the_composite_value()
    {
        var filter = Find("Workstations only");
        var query = Assert.Single(filter.Queries);

        Assert.Equal(@"root\CIMv2", query.Namespace);
        Assert.Equal("SELECT * FROM Win32_OperatingSystem WHERE ProductType = 1", query.Query);
    }

    [Fact]
    public void Keeps_a_semicolon_inside_a_single_query()
    {
        // The composite format separates fields with semicolons, so a query
        // containing one would be cut in half by a naive split.
        var query = Assert.Single(Find("Name has a semicolon in the query").Queries);

        Assert.Equal("SELECT * FROM Win32_Product WHERE Name = \"Thing; Other\"", query.Query);
    }

    [Fact]
    public void Reads_a_filter_with_several_queries()
    {
        var filter = Find("Laptops with a battery");

        Assert.Equal(2, filter.Queries.Count);
        Assert.Equal("SELECT * FROM Win32_Battery WHERE Availability = 2", filter.Queries[0].Query);
        Assert.Equal("SELECT * FROM Win32_ComputerSystem", filter.Queries[1].Query);
    }

    [Fact]
    public void Keeps_the_raw_value_even_when_the_query_cannot_be_parsed()
    {
        var filter = Find("Anything at all");

        // Still assignable, and the operator can still see what the directory holds.
        Assert.Empty(filter.Queries);
        Assert.Equal("garbage that is not a composite value", filter.RawQuery);
    }

    [Fact]
    public void Reads_the_identifier_description_and_author()
    {
        var filter = Find("Workstations only");

        Assert.Equal(Guid.Parse("9B4C4A1E-2C7C-4E4D-9C6E-6F5B2A1D0001"), filter.Id);
        Assert.Equal("Excludes servers and domain controllers.", filter.Description);
        Assert.Equal(@"CONTOSO\admin", filter.Author);
        Assert.Equal(
            new DateTimeOffset(2026, 3, 14, 9, 12, 0, TimeSpan.Zero),
            filter.ChangedAt);
    }

    [Fact]
    public void Reports_a_blank_description_as_missing()
    {
        Assert.Null(Find("Laptops with a battery").Description);
    }

    [Fact]
    public void Reads_a_domain_with_no_filters()
    {
        // A domain where none was ever created has no container at all, which the
        // script reports as a problem rather than an error.
        const string json = """
            {"ok":true,"data":{"domain":"contoso.com","filters":[],
             "problems":["No WMI filter container in this domain; none have ever been created."]}}
            """;

        Assert.Empty(WmiFilterMapper.FromJson(json));
        Assert.Single(WmiFilterMapper.ProblemsFromJson(json));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1;3;10;0;WQL;root\\CIMv2;")]
    public void Survives_a_query_value_with_nothing_in_it(string? raw)
    {
        Assert.Empty(WmiFilterMapper.ParseQueries(raw));
    }
}
