using Edict.GroupPolicy.Models;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// Turns the containers script's JSON into <see cref="ScopeOfManagement"/> values.
/// </summary>
/// <remarks>
/// Separate from the gateway so it can be tested against captured output without a
/// domain, the same way <see cref="InventoryMapper"/> is. Everything interpretive
/// happens here: the script fetches and does not decide.
/// </remarks>
public static class ScopeMapper
{
    public static IReadOnlyList<ScopeOfManagement> FromJson(string json) =>
        Map(ScriptEnvelopeReader.Read<ScopesData>(json, "The containers script"));

    /// <summary>Problems the script reported, for logging.</summary>
    public static IReadOnlyList<string> ProblemsFromJson(string json) =>
        ScriptEnvelopeReader.Read<ScopesData>(json, "The containers script").Problems;

    internal static IReadOnlyList<ScopeOfManagement> Map(ScopesData data) =>
        [.. data.Scopes
            .Where(dto => !string.IsNullOrWhiteSpace(dto.DistinguishedName))
            .Select(Map)
            .OrderBy(s => s.Type)
            .ThenBy(s => s.Path, StringComparer.OrdinalIgnoreCase)];

    private static ScopeOfManagement Map(SomDto dto)
    {
        var dn = dto.DistinguishedName ?? string.Empty;

        // The domain root has no name attribute worth showing, and a canonical name
        // is what an operator recognises, so prefer it and fall back to the DN.
        var path = dto.CanonicalName is { Length: > 0 } canonical ? canonical : dn;

        return new ScopeOfManagement(
            dn,
            dto.Name is { Length: > 0 } name ? name : path,
            path,
            dto.Type switch
            {
                "Domain" => SomType.Domain,
                "OrganizationalUnit" => SomType.OrganizationalUnit,
                "Site" => SomType.Site,
                _ => SomType.Unknown,
            },
            dto.BlocksInheritance,

            // An unparsable gPLink entry is dropped rather than guessed at; the
            // consequence is only a missing "already linked" marker, and
            // GpLinkParser has already reported it in the inventory.
            [.. GpLinkParser.Parse(dto.GpLink).Entries.Select(e => e.GpoId)]);
    }
}
