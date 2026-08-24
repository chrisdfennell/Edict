using Edict.GroupPolicy.Models;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// Turns the inventory script's JSON envelope into the domain model. Kept
/// separate from the process runner so it can be tested against fixture JSON
/// without a domain, a PowerShell process, or RSAT. See DECISIONS.md D7.
/// </summary>
public static class InventoryMapper
{
    public static GpoInventory FromJson(string json, DateTimeOffset retrievedAt) =>
        Map(ScriptEnvelopeReader.Read<InventoryData>(json, "The inventory script"), retrievedAt);

    private static GpoInventory Map(InventoryData data, DateTimeOffset retrievedAt)
    {
        var warnings = new List<string>(data.SomErrors);

        // GPO id -> every link pointing at it.
        var linksByGpo = new Dictionary<Guid, List<GpoLink>>();

        foreach (var som in data.Soms)
        {
            var parsed = GpLinkParser.Parse(som.GpLink);
            var somName = som.Name ?? som.DistinguishedName ?? "(unnamed)";

            foreach (var raw in parsed.Unparsable)
            {
                warnings.Add($"Could not parse a gPLink entry on '{somName}': {raw}");
            }

            foreach (var entry in parsed.Entries)
            {
                var link = new GpoLink(
                    SomName: somName,
                    SomPath: som.CanonicalName is { Length: > 0 }
                        ? som.CanonicalName
                        : som.DistinguishedName ?? somName,
                    SomDistinguishedName: som.DistinguishedName ?? string.Empty,
                    SomType: ParseSomType(som.Type),
                    Order: entry.Order,
                    Enabled: entry.Enabled,
                    Enforced: entry.Enforced,
                    SomBlocksInheritance: som.BlocksInheritance);

                if (!linksByGpo.TryGetValue(entry.GpoId, out var list))
                {
                    list = [];
                    linksByGpo[entry.GpoId] = list;
                }

                list.Add(link);
            }
        }

        var domain = data.Domain ?? string.Empty;
        var gpos = new List<GpoInfo>(data.Gpos.Count);
        var known = new HashSet<Guid>();

        foreach (var dto in data.Gpos)
        {
            if (!Guid.TryParse(dto.Id, out var id))
            {
                warnings.Add($"Skipped a GPO with an unreadable identifier: '{dto.Id}'.");
                continue;
            }

            known.Add(id);

            var links = linksByGpo.TryGetValue(id, out var found)
                ? found.OrderBy(l => l.SomPath, StringComparer.OrdinalIgnoreCase)
                       .ThenBy(l => l.Order)
                       .ToList()
                : [];

            gpos.Add(MapSingle(dto, id, domain, links));
        }

        // A link pointing at a GPO we did not enumerate means either a cross-domain
        // link or an orphaned link left behind by a deleted GPO. Both are worth an
        // operator's attention rather than being silently dropped.
        foreach (var (gpoId, links) in linksByGpo)
        {
            if (known.Contains(gpoId))
            {
                continue;
            }

            var where = string.Join(", ", links.Select(l => l.SomPath).Distinct());
            warnings.Add(
                $"A link on {where} points at GPO {gpoId:B}, which was not found in " +
                $"'{domain}'. It may be cross-domain, or the GPO may have been deleted.");
        }

        gpos.Sort(static (a, b) =>
            string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));

        return new GpoInventory(domain, gpos, retrievedAt, warnings);
    }

    /// <summary>
    /// Maps one GPO. Shared with the write path, where New-GPO returns a single
    /// freshly created GPO that has no links and no readable permissions yet.
    /// </summary>
    internal static GpoInfo MapSingle(
        GpoDto dto,
        Guid id,
        string? domain = null,
        IReadOnlyList<GpoLink>? links = null) => new()
        {
            Id = id,
            DisplayName = dto.DisplayName ?? "(unnamed)",
            Description = NullIfBlank(dto.Description),
            Domain = dto.DomainName ?? domain ?? string.Empty,
            Owner = NullIfBlank(dto.Owner),
            CreationTime = dto.CreationTime,
            ModificationTime = dto.ModificationTime,
            Status = ParseStatus(dto.GpoStatus),
            Computer = new GpoVersion(dto.ComputerDsVersion, dto.ComputerSysvolVersion),
            User = new GpoVersion(dto.UserDsVersion, dto.UserSysvolVersion),
            WmiFilter = dto.WmiFilterName is { Length: > 0 }
                ? new WmiFilterInfo(dto.WmiFilterName, NullIfBlank(dto.WmiFilterDescription))
                : null,
            Links = links ?? [],
            Permissions = dto.Permissions.Select(MapPermission).ToList(),
            PermissionError = NullIfBlank(dto.PermissionError),
        };

    /// <summary>
    /// Also used for the permissions read back after a security filtering change,
    /// so what the operator sees afterwards is mapped the same way as what they saw
    /// before it.
    /// </summary>
    internal static GpoTrustee MapPermission(PermissionDto dto) => new(
        Name: dto.Trustee ?? dto.Sid ?? "(unknown)",
        Sid: NullIfBlank(dto.Sid),
        Permission: ParsePermission(dto.Permission),
        Denied: dto.Denied);

    private static GpoStatus ParseStatus(string? value) => value switch
    {
        "AllSettingsEnabled" => GpoStatus.AllSettingsEnabled,
        "UserSettingsDisabled" => GpoStatus.UserSettingsDisabled,
        "ComputerSettingsDisabled" => GpoStatus.ComputerSettingsDisabled,
        "AllSettingsDisabled" => GpoStatus.AllSettingsDisabled,
        _ => GpoStatus.Unknown,
    };

    private static SomType ParseSomType(string? value) => value switch
    {
        "Domain" => SomType.Domain,
        "OrganizationalUnit" => SomType.OrganizationalUnit,
        "Site" => SomType.Site,
        _ => SomType.Unknown,
    };

    // Values come from the GroupPolicy module's GPPermissionType enumeration.
    private static GpoPermission ParsePermission(string? value) => value switch
    {
        "GpoRead" => GpoPermission.Read,
        "GpoApply" => GpoPermission.Apply,
        "GpoEdit" => GpoPermission.Edit,
        "GpoEditDeleteModifySecurity" => GpoPermission.EditDeleteModifySecurity,
        _ => GpoPermission.Unknown,
    };


    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
