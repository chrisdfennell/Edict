using System.Text.Json.Serialization;

namespace Edict.GroupPolicy.PowerShell;

/// <summary>The envelope every script returns. See DECISIONS.md D6.</summary>
internal sealed class ScriptEnvelope<T>
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("data")]
    public T? Data { get; set; }

    [JsonPropertyName("error")]
    public ScriptError? Error { get; set; }
}

internal sealed class ScriptError
{
    [JsonPropertyName("category")]
    public string? Category { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("detail")]
    public string? Detail { get; set; }
}

internal sealed class InventoryData
{
    [JsonPropertyName("domain")]
    public string? Domain { get; set; }

    [JsonPropertyName("gpos")]
    public List<GpoDto> Gpos { get; set; } = [];

    [JsonPropertyName("soms")]
    public List<SomDto> Soms { get; set; } = [];

    [JsonPropertyName("somErrors")]
    public List<string> SomErrors { get; set; } = [];
}

internal sealed class GpoDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("owner")] public string? Owner { get; set; }
    [JsonPropertyName("domainName")] public string? DomainName { get; set; }
    [JsonPropertyName("creationTime")] public DateTimeOffset CreationTime { get; set; }
    [JsonPropertyName("modificationTime")] public DateTimeOffset ModificationTime { get; set; }
    [JsonPropertyName("gpoStatus")] public string? GpoStatus { get; set; }
    [JsonPropertyName("computerDsVersion")] public int ComputerDsVersion { get; set; }
    [JsonPropertyName("computerSysvolVersion")] public int ComputerSysvolVersion { get; set; }
    [JsonPropertyName("userDsVersion")] public int UserDsVersion { get; set; }
    [JsonPropertyName("userSysvolVersion")] public int UserSysvolVersion { get; set; }
    [JsonPropertyName("wmiFilterName")] public string? WmiFilterName { get; set; }
    [JsonPropertyName("wmiFilterDescription")] public string? WmiFilterDescription { get; set; }
    [JsonPropertyName("permissions")] public List<PermissionDto> Permissions { get; set; } = [];
    [JsonPropertyName("permissionError")] public string? PermissionError { get; set; }
}

internal sealed class PermissionDto
{
    [JsonPropertyName("trustee")] public string? Trustee { get; set; }
    [JsonPropertyName("sid")] public string? Sid { get; set; }
    [JsonPropertyName("permission")] public string? Permission { get; set; }
    [JsonPropertyName("denied")] public bool Denied { get; set; }
}

internal sealed class SomDto
{
    [JsonPropertyName("distinguishedName")] public string? DistinguishedName { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("canonicalName")] public string? CanonicalName { get; set; }
    [JsonPropertyName("gpLink")] public string? GpLink { get; set; }
    [JsonPropertyName("blocksInheritance")] public bool BlocksInheritance { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
}

internal sealed class BackupResultDto
{
    [JsonPropertyName("backupId")] public string? BackupId { get; set; }
    [JsonPropertyName("gpoId")] public string? GpoId { get; set; }
    [JsonPropertyName("gpoDisplayName")] public string? GpoDisplayName { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("takenAt")] public DateTimeOffset TakenAt { get; set; }
}

internal sealed class ImportResultDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; set; }
}

internal sealed class DeleteResultDto
{
    [JsonPropertyName("deleted")] public bool Deleted { get; set; }
}

internal sealed class ScopesData
{
    [JsonPropertyName("domain")] public string? Domain { get; set; }
    [JsonPropertyName("scopes")] public List<SomDto> Scopes { get; set; } = [];
    [JsonPropertyName("problems")] public List<string> Problems { get; set; } = [];
}

internal sealed class WmiFilterDto
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("rawQuery")] public string? RawQuery { get; set; }
    [JsonPropertyName("author")] public string? Author { get; set; }
    [JsonPropertyName("distinguishedName")] public string? DistinguishedName { get; set; }
    [JsonPropertyName("changedAt")] public string? ChangedAt { get; set; }
}

internal sealed class WmiFiltersData
{
    [JsonPropertyName("domain")] public string? Domain { get; set; }
    [JsonPropertyName("filters")] public List<WmiFilterDto> Filters { get; set; } = [];
    [JsonPropertyName("problems")] public List<string> Problems { get; set; } = [];
}

internal sealed class WmiFilterResultDto
{
    [JsonPropertyName("gpoId")] public string? GpoId { get; set; }
    [JsonPropertyName("filterName")] public string? FilterName { get; set; }
    [JsonPropertyName("filterQuery")] public string? FilterQuery { get; set; }
}

internal sealed class PrincipalDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("accountName")] public string? AccountName { get; set; }
    [JsonPropertyName("distinguishedName")] public string? DistinguishedName { get; set; }
    [JsonPropertyName("sid")] public string? Sid { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("wellKnown")] public bool WellKnown { get; set; }
}

internal sealed class PrincipalsData
{
    [JsonPropertyName("principals")] public List<PrincipalDto> Principals { get; set; } = [];
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
}

internal sealed class PermissionResultDto
{
    [JsonPropertyName("trustee")] public string? Trustee { get; set; }
    [JsonPropertyName("permissionLevel")] public string? PermissionLevel { get; set; }
    [JsonPropertyName("permissions")] public List<PermissionDto> Permissions { get; set; } = [];
    [JsonPropertyName("permissionError")] public string? PermissionError { get; set; }
}

internal sealed class LinkResultDto
{
    [JsonPropertyName("target")] public string? Target { get; set; }
}
