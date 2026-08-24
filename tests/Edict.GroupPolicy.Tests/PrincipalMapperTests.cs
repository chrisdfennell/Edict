using Edict.GroupPolicy.Models;
using Edict.GroupPolicy.PowerShell;

namespace Edict.GroupPolicy.Tests;

/// <summary>
/// The picker behind "who does this GPO apply to". Picking the wrong principal
/// here grants Apply to something the operator did not mean.
/// </summary>
public class PrincipalMapperTests
{
    private static PrincipalSearchResult Load() =>
        PrincipalMapper.FromJson(Fixtures.Read("principals-ok.json"));

    private static DirectoryPrincipal Find(string name) =>
        Load().Principals.Single(p => p.Name == name);

    [Fact]
    public void Reads_every_principal_that_has_a_name()
    {
        // Five of the six in the fixture: one has no name and cannot be granted
        // anything, so offering it would only produce a failure later.
        Assert.Equal(5, Load().Principals.Count);
    }

    [Fact]
    public void Puts_well_known_principals_first()
    {
        // Authenticated Users sorts after "Alex Worth" alphabetically, so this only
        // holds if being well known wins.
        Assert.Equal("Authenticated Users", Load().Principals[0].Name);
        Assert.True(Load().Principals[0].IsWellKnown);
    }

    [Fact]
    public void Sorts_the_rest_by_name()
    {
        Assert.Equal(
            ["Alex Worth", "DESKTOP-01", "Unclassified Object", "Workstation Admins"],
            Load().Principals.Skip(1).Select(p => p.Name));
    }

    [Fact]
    public void Recognises_each_principal_type()
    {
        Assert.Equal(TrusteeType.Group, Find("Workstation Admins").Type);
        Assert.Equal(TrusteeType.Computer, Find("DESKTOP-01").Type);
        Assert.Equal(TrusteeType.User, Find("Alex Worth").Type);
    }

    [Fact]
    public void Treats_an_unrecognised_type_as_a_user()
    {
        // Set-GPPermission has to be told a type. User is the safest guess: it
        // grants nothing wider than the single object, and a wrong guess fails at
        // the cmdlet rather than silently granting something else.
        Assert.Equal(TrusteeType.User, Find("Unclassified Object").Type);
    }

    [Fact]
    public void Keeps_the_account_name_and_sid()
    {
        var group = Find("Workstation Admins");

        Assert.Equal("WkstnAdmins", group.AccountName);
        Assert.Equal("S-1-5-21-1111111111-2222222222-3333333333-1104", group.Sid);
    }

    [Fact]
    public void Reports_blank_fields_as_missing_rather_than_empty()
    {
        Assert.Null(Find("Unclassified Object").AccountName);
        Assert.Null(Find("Unclassified Object").Sid);
        Assert.Null(Find("Authenticated Users").DistinguishedName);
    }

    [Fact]
    public void Says_when_the_directory_had_more_matches()
    {
        // A picker that quietly hides the account someone is looking for is worse
        // than one that admits the list is incomplete.
        Assert.True(Load().Truncated);
    }

    [Fact]
    public void Returns_nothing_for_an_empty_result()
    {
        const string json = """{"ok":true,"data":{"principals":[],"truncated":false}}""";

        var result = PrincipalMapper.FromJson(json);

        Assert.Empty(result.Principals);
        Assert.False(result.Truncated);
    }
}
