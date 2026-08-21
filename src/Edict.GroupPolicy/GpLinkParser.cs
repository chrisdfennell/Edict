using System.Globalization;
using System.Text.RegularExpressions;

namespace Edict.GroupPolicy;

/// <summary>One link parsed out of a scope of management's gPLink attribute.</summary>
public sealed record GpLinkEntry(
    Guid GpoId,
    string GpoDistinguishedName,
    int Order,
    bool Enabled,
    bool Enforced);

/// <summary>
/// Parsed gPLink, plus anything in the attribute we could not make sense of.
/// Unparsable entries are reported rather than dropped: a link we cannot read is
/// a link whose precedence we are misrepresenting.
/// </summary>
public sealed record GpLinkParseResult(
    IReadOnlyList<GpLinkEntry> Entries,
    IReadOnlyList<string> Unparsable)
{
    public static readonly GpLinkParseResult Empty = new([], []);
}

/// <summary>
/// Reads the gPLink attribute of a domain, OU or site.
///
/// Format is a concatenation of bracketed entries:
///     [LDAP://cn={GUID},cn=policies,cn=system,DC=example,DC=com;0][LDAP://...;2]
///
/// The trailing integer is a flags field: bit 0 (1) means the link is disabled,
/// bit 1 (2) means the link is enforced (formerly "No Override").
/// </summary>
public static partial class GpLinkParser
{
    private const int FlagLinkDisabled = 1;
    private const int FlagEnforced = 2;

    [GeneratedRegex(@"\[([^\]]*)\]", RegexOptions.CultureInvariant)]
    private static partial Regex EntryPattern();

    [GeneratedRegex(
        @"^cn=(?<guid>\{[0-9a-fA-F-]{36}\}),",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex GuidPattern();

    public static GpLinkParseResult Parse(string? gpLink)
    {
        if (string.IsNullOrWhiteSpace(gpLink))
        {
            return GpLinkParseResult.Empty;
        }

        var raw = EntryPattern().Matches(gpLink)
            .Select(m => m.Groups[1].Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();

        var entries = new List<GpLinkEntry>(raw.Count);
        var unparsable = new List<string>();

        for (var i = 0; i < raw.Count; i++)
        {
            // gPLink lists links in reverse order of precedence: the LAST entry in
            // the string is the one GPMC shows as link order 1, and it wins.
            //
            // UNVERIFIED (see DECISIONS.md D8) — confirm against GPMC's displayed
            // link order before Slice 4. Presenting precedence backwards would
            // actively mislead an operator.
            var order = raw.Count - i;

            if (TryParseEntry(raw[i], order, out var entry))
            {
                entries.Add(entry);
            }
            else
            {
                unparsable.Add(raw[i]);
            }
        }

        // Return in precedence order so callers do not have to re-sort.
        entries.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        return new GpLinkParseResult(entries, unparsable);
    }

    private static bool TryParseEntry(string raw, int order, out GpLinkEntry entry)
    {
        entry = null!;

        var separator = raw.LastIndexOf(';');
        if (separator < 0)
        {
            return false;
        }

        var path = raw[..separator].Trim();
        var flagText = raw[(separator + 1)..].Trim();

        if (!int.TryParse(flagText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags))
        {
            return false;
        }

        const string ldapPrefix = "LDAP://";
        if (!path.StartsWith(ldapPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var dn = path[ldapPrefix.Length..];

        // A server-qualified path (LDAP://dc01.example.com/cn={...},...) is legal.
        // Strip the host so we are left with the distinguished name.
        var slash = dn.IndexOf('/');
        if (slash >= 0)
        {
            dn = dn[(slash + 1)..];
        }

        var guidMatch = GuidPattern().Match(dn);
        if (!guidMatch.Success || !Guid.TryParse(guidMatch.Groups["guid"].Value, out var id))
        {
            return false;
        }

        entry = new GpLinkEntry(
            GpoId: id,
            GpoDistinguishedName: dn,
            Order: order,
            Enabled: (flags & FlagLinkDisabled) == 0,
            Enforced: (flags & FlagEnforced) != 0);

        return true;
    }
}
