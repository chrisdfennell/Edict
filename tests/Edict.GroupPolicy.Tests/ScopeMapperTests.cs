using Edict.GroupPolicy.Models;
using Edict.GroupPolicy.PowerShell;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// The list of containers is what the link picker offers, so a mistake here shows
/// up as linking a GPO somewhere other than where the operator meant to.
/// </summary>
public class ScopeMapperTests
{
    private static readonly Guid Baseline = Guid.Parse("a1111111-1111-1111-1111-111111111111");
    private static readonly Guid Rdp = Guid.Parse("b2222222-2222-2222-2222-222222222222");
    private static readonly Guid Draft = Guid.Parse("c3333333-3333-3333-3333-333333333333");

    private static IReadOnlyList<ScopeOfManagement> Load() =>
        ScopeMapper.FromJson(Fixtures.Read("scopes-ok.json"));

    private static ScopeOfManagement Find(string name) =>
        Load().Single(s => s.Name == name);

    [Fact]
    public void Reads_every_container()
    {
        Assert.Equal(5, Load().Count);
    }

    [Fact]
    public void Reads_containers_with_no_links()
    {
        // The whole point of this script rather than the inventory: an OU nothing is
        // linked to is exactly the one an operator wants to link to.
        var servers = Find("Servers");

        Assert.Empty(servers.LinkedGpoIds);
        Assert.Equal("contoso.com/Servers", servers.Path);
    }

    [Fact]
    public void Recognises_each_container_type()
    {
        Assert.Equal(SomType.Domain, Find("contoso").Type);
        Assert.Equal(SomType.OrganizationalUnit, Find("Workstations").Type);
        Assert.Equal(SomType.Site, Find("Default-First-Site-Name").Type);
    }

    [Fact]
    public void Orders_the_domain_first_then_organisational_units_then_sites()
    {
        Assert.Equal(
            [SomType.Domain, SomType.OrganizationalUnit, SomType.OrganizationalUnit,
             SomType.OrganizationalUnit, SomType.Site],
            Load().Select(s => s.Type));
    }

    [Fact]
    public void Prefers_the_canonical_name_as_the_path()
    {
        Assert.Equal("contoso.com/Workstations", Find("Workstations").Path);
        Assert.Equal("OU=Workstations,DC=contoso,DC=com", Find("Workstations").DistinguishedName);
    }

    [Fact]
    public void Falls_back_to_the_distinguished_name_when_there_is_no_canonical_name()
    {
        Assert.Equal("OU=Half read,DC=contoso,DC=com", Find("Half read").Path);
    }

    [Fact]
    public void Reads_which_gpos_are_linked_to_a_container()
    {
        Assert.Equal([Baseline], Find("contoso").LinkedGpoIds);
        // In precedence order, not the order they appear in gPLink: the last entry
        // in the attribute is link order 1.
        Assert.Equal([Rdp, Draft], Find("Workstations").LinkedGpoIds);
    }

    [Fact]
    public void Counts_a_disabled_link_as_a_link()
    {
        // The Draft link in the fixture is disabled. It still occupies the container,
        // so offering to link the same GPO again would fail against the real domain.
        Assert.Contains(Draft, Find("Workstations").LinkedGpoIds);
    }

    [Fact]
    public void Keeps_the_links_it_could_read_when_one_entry_is_unparsable()
    {
        // Dropping the whole container would hide somewhere the operator can link to;
        // trusting the garbage would be worse.
        Assert.Equal([Rdp], Find("Half read").LinkedGpoIds);
    }

    [Fact]
    public void Reads_blocked_inheritance()
    {
        Assert.True(Find("Workstations").BlocksInheritance);
        Assert.False(Find("Servers").BlocksInheritance);
    }

    [Fact]
    public void Surfaces_the_problems_the_script_reported()
    {
        var problems = ScopeMapper.ProblemsFromJson(Fixtures.Read("scopes-ok.json"));

        // A search that failed means the list is incomplete. It must not be silent.
        Assert.Single(problems);
        Assert.Contains("access is denied", problems[0]);
    }

    [Fact]
    public void Ignores_a_container_with_no_distinguished_name()
    {
        const string json = """
            {"ok":true,"data":{"domain":"d","scopes":[
              {"distinguishedName":"","name":"Broken","type":"OrganizationalUnit"},
              {"distinguishedName":"OU=Real,DC=d","name":"Real","type":"OrganizationalUnit"}
            ],"problems":[]}}
            """;

        // There is nothing to link to without a DN, and offering it would fail at
        // the point of no return rather than here.
        var scopes = ScopeMapper.FromJson(json);

        Assert.Equal("Real", Assert.Single(scopes).Name);
    }
}
