using Edict.GroupPolicy.Models;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// Turns the directory search script's JSON into <see cref="DirectoryPrincipal"/>
/// values, so the picker's ordering and type mapping can be tested without a
/// domain. Same arrangement as <see cref="ScopeMapper"/>.
/// </summary>
public static class PrincipalMapper
{
    public static PrincipalSearchResult FromJson(string json) =>
        Map(ScriptEnvelopeReader.Read<PrincipalsData>(json, "The directory search"));

    internal static PrincipalSearchResult Map(PrincipalsData data) =>
        new(
            [.. data.Principals
                .Where(dto => !string.IsNullOrWhiteSpace(dto.Name))
                .Select(Map)
                // Well-known principals first. Authenticated Users is the answer in
                // the common case, and a directory full of user accounts would
                // otherwise bury it.
                .OrderByDescending(p => p.IsWellKnown)
                .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)],
            data.Truncated);

    private static DirectoryPrincipal Map(PrincipalDto dto) => new(
        dto.Name!,
        NullIfBlank(dto.AccountName),
        NullIfBlank(dto.DistinguishedName),
        NullIfBlank(dto.Sid),
        dto.Type switch
        {
            "Group" => TrusteeType.Group,
            "Computer" => TrusteeType.Computer,
            _ => TrusteeType.User,
        },
        dto.WellKnown);

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
