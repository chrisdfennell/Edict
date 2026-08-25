using System.Globalization;
using Edict.GroupPolicy.Models;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>
/// Turns the WMI filter script's JSON into <see cref="WmiFilterDefinition"/>
/// values, including pulling the WQL out of <c>msWMI-Parm2</c>.
/// </summary>
public static class WmiFilterMapper
{
    public static IReadOnlyList<WmiFilterDefinition> FromJson(string json) =>
        Map(ScriptEnvelopeReader.Read<WmiFiltersData>(json, "The WMI filter script"));

    public static IReadOnlyList<string> ProblemsFromJson(string json) =>
        ScriptEnvelopeReader.Read<WmiFiltersData>(json, "The WMI filter script").Problems;

    internal static IReadOnlyList<WmiFilterDefinition> Map(WmiFiltersData data) =>
        [.. data.Filters
            .Select(Map)
            .Where(f => f is not null)
            .Select(f => f!)
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)];

    private static WmiFilterDefinition? Map(WmiFilterDto dto)
    {
        // A filter whose identifier will not parse cannot be assigned to anything,
        // so offering it would only produce a failure at the point of no return.
        if (!Guid.TryParse(dto.Id, out var id))
        {
            return null;
        }

        return new WmiFilterDefinition(
            id,
            dto.Name is { Length: > 0 } name ? name : id.ToString("B"),
            NullIfBlank(dto.Description),
            ParseQueries(dto.RawQuery),
            NullIfBlank(dto.RawQuery),
            NullIfBlank(dto.Author),
            dto.DistinguishedName ?? string.Empty,
            ParseTime(dto.ChangedAt));
    }

    /// <summary>
    /// Pulls the queries out of the composite <c>msWMI-Parm2</c> value, which looks
    /// like <c>1;3;10;49;WQL;root\CIMv2;SELECT * FROM Win32_OperatingSystem ...;</c>
    /// </summary>
    /// <remarks>
    /// The leading numbers are a version and character counts. Rather than trust
    /// those counts, this finds the <c>WQL</c> markers and reads the namespace and
    /// query that follow each one.
    ///
    /// The single-query case — which is almost every filter in practice — rejoins
    /// everything after the namespace, so a query containing a semicolon inside a
    /// string literal survives. With several queries there is no way to tell such a
    /// semicolon from a separator, so each query is taken as one field and a
    /// mangled one is a display problem only: the raw value is kept alongside, and
    /// nothing here is ever written back.
    /// </remarks>
    public static IReadOnlyList<WmiFilterQuery> ParseQueries(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var fields = raw.Split(';');

        var markers = fields
            .Select((field, index) => (field, index))
            .Where(x => string.Equals(x.field, "WQL", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.index)
            .ToList();

        if (markers.Count == 0)
        {
            return [];
        }

        var queries = new List<WmiFilterQuery>(markers.Count);

        foreach (var marker in markers)
        {
            if (marker + 2 >= fields.Length)
            {
                continue;
            }

            var scope = fields[marker + 1];

            var query = markers.Count == 1
                ? string.Join(';', fields.Skip(marker + 2)).TrimEnd(';').Trim()
                : fields[marker + 2].Trim();

            if (query.Length > 0)
            {
                queries.Add(new WmiFilterQuery(scope, query));
            }
        }

        return queries;
    }

    private static DateTimeOffset? ParseTime(string? value) =>
        DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
