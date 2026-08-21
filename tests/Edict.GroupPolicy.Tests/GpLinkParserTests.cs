using Edict.GroupPolicy;

namespace Edict.GroupPolicy.Tests;

public class GpLinkParserTests
{
    private const string Baseline = "{A1111111-1111-1111-1111-111111111111}";
    private const string Rdp = "{B2222222-2222-2222-2222-222222222222}";
    private const string Suffix = ",cn=policies,cn=system,DC=contoso,DC=com";

    private static string Link(string guid, int flags) =>
        $"[LDAP://cn={guid}{Suffix};{flags}]";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Parse_returns_empty_for_absent_gplink(string? value)
    {
        var result = GpLinkParser.Parse(value);

        Assert.Empty(result.Entries);
        Assert.Empty(result.Unparsable);
    }

    [Fact]
    public void Parse_reads_the_gpo_identifier()
    {
        var result = GpLinkParser.Parse(Link(Baseline, 0));

        var entry = Assert.Single(result.Entries);
        Assert.Equal(Guid.Parse(Baseline), entry.GpoId);
        Assert.Equal($"cn={Baseline}{Suffix}", entry.GpoDistinguishedName);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(2, true, true)]
    [InlineData(3, false, true)]
    public void Parse_reads_the_flags_field(int flags, bool expectedEnabled, bool expectedEnforced)
    {
        var result = GpLinkParser.Parse(Link(Baseline, flags));

        var entry = Assert.Single(result.Entries);
        Assert.Equal(expectedEnabled, entry.Enabled);
        Assert.Equal(expectedEnforced, entry.Enforced);
    }

    [Fact]
    public void Parse_gives_the_last_entry_the_highest_precedence()
    {
        // gPLink lists links in reverse precedence order, so the entry written last
        // is the one GPMC shows as link order 1. Getting this backwards would present
        // an operator with precedence that is exactly wrong. See DECISIONS.md D8.
        var result = GpLinkParser.Parse(Link(Rdp, 0) + Link(Baseline, 0));

        Assert.Equal(2, result.Entries.Count);

        Assert.Equal(Guid.Parse(Baseline), result.Entries[0].GpoId);
        Assert.Equal(1, result.Entries[0].Order);

        Assert.Equal(Guid.Parse(Rdp), result.Entries[1].GpoId);
        Assert.Equal(2, result.Entries[1].Order);
    }

    [Fact]
    public void Parse_returns_entries_in_precedence_order()
    {
        var result = GpLinkParser.Parse(Link(Rdp, 0) + Link(Baseline, 0));

        Assert.Equal([1, 2], result.Entries.Select(e => e.Order));
    }

    [Fact]
    public void Parse_accepts_a_server_qualified_path()
    {
        var result = GpLinkParser.Parse(
            $"[LDAP://dc01.contoso.com/cn={Baseline}{Suffix};0]");

        var entry = Assert.Single(result.Entries);
        Assert.Equal(Guid.Parse(Baseline), entry.GpoId);
        Assert.Equal($"cn={Baseline}{Suffix}", entry.GpoDistinguishedName);
    }

    [Theory]
    [InlineData("[this is not a link]")]
    [InlineData("[LDAP://cn=not-a-guid,cn=policies;0]")]
    [InlineData("[LDAP://cn={A1111111-1111-1111-1111-111111111111},cn=policies;notanumber]")]
    [InlineData("[ftp://cn={A1111111-1111-1111-1111-111111111111},cn=policies;0]")]
    public void Parse_reports_entries_it_cannot_read(string raw)
    {
        var result = GpLinkParser.Parse(raw);

        Assert.Empty(result.Entries);
        Assert.Single(result.Unparsable);
    }

    [Fact]
    public void Parse_keeps_good_entries_alongside_bad_ones()
    {
        var result = GpLinkParser.Parse(Link(Baseline, 0) + "[garbage]");

        Assert.Single(result.Entries);
        Assert.Single(result.Unparsable);
    }

    [Fact]
    public void Parse_counts_unreadable_entries_when_assigning_precedence()
    {
        // An entry we cannot read still occupies a precedence slot. Ignoring it
        // would silently promote every link below it.
        var result = GpLinkParser.Parse("[garbage]" + Link(Baseline, 0));

        var entry = Assert.Single(result.Entries);
        Assert.Equal(1, entry.Order);

        var result2 = GpLinkParser.Parse(Link(Baseline, 0) + "[garbage]");

        var entry2 = Assert.Single(result2.Entries);
        Assert.Equal(2, entry2.Order);
    }
}
